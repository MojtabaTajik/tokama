using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>What a press of "Try it" came to. Only <see cref="Started"/> and <see cref="Shown"/> may have written.</summary>
internal enum TryStartKind
{
    /// <summary>Runs are queued.</summary>
    Started,

    /// <summary>This text and the saved list have both run already: the result is the open try, and nothing is paid.</summary>
    Shown,

    /// <summary>A try of this text is under way.</summary>
    UnderWay,

    /// <summary>A try of another text is under way.</summary>
    Busy,

    /// <summary>The text is the saved list.</summary>
    NothingToTry,

    /// <summary>There is no saved list, or no finished quiz that is recent enough.</summary>
    Unavailable,

    /// <summary>No key that a run could use; <see cref="TryStart.ErrorKind"/> says why.</summary>
    NoKey,

    /// <summary>The tries of 24 hours are used up until <see cref="TryStart.FreeAt"/>.</summary>
    LimitReached,
}

internal sealed record TryStart(TryStartKind Kind, string? ErrorKind = null, DateTimeOffset? FreeAt = null);

/// <summary>
/// The writes of tries, and the limit. The open try is the newest one with a baseline whose <c>ClosedAt</c> is empty.
/// </summary>
internal sealed class TryStore(TokamaDbContext db, AiRegistry registry, TimeProvider time)
{
    public const int TriesPerDay = 10;

    /// <summary>A run that failed with one of these sent nothing, so it does not count and has no date of a call.</summary>
    private static readonly string[] _neverCalled =
        [AiErrorKinds.NoKey, AiErrorKinds.KeyUnreadable, AiErrorKinds.ModelUnavailable];

    private const int _textChars = 1500;
    private const int _authorChars = 100;

    private static readonly TimeSpan _window = TimeSpan.FromHours(24);

    /// <summary>
    /// What a run of this text sends. The date is the quiz's, so that two runs of one quiz read the same. An article
    /// whose text is not frozen yet is empty here, which an estimate counts as full length; a queued run has them all.
    /// </summary>
    public static TrialRequest Request(
        Quiz quiz, IReadOnlyList<QuizArticle> articles, string provider, string model, string text) =>
        new(provider, model, DateOnly.FromDateTime(quiz.CreatedAt.UtcDateTime), text,
        [
            .. articles.Select(a => new TrialArticle(
                a.Position, a.Title, a.Source, a.PublishedAt, a.TryText ?? "", a.Author)),
        ]);

    /// <summary>
    /// Queues a try of <paramref name="text"/>, a list that passed the checks of a save, made from the version
    /// <paramref name="baseId"/>. Everything is read and written in one transaction, so that two presses can't both
    /// start.
    /// </summary>
    public async Task<TryStart> StartAsync(long baseId, string text, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var underWay = await db.InterestTries
            .Where(t => t.BaselineId != null && (t.Status == TryStatus.Waiting || t.Status == TryStatus.Queued))
            .Select(t => t.Text)
            .FirstOrDefaultAsync(ct);
        if (underWay is not null)
        {
            return new TryStart(underWay == text ? TryStartKind.UnderWay : TryStartKind.Busy);
        }

        var now = time.GetDbNow();
        var (quiz, articles, stale) = await QuizStore.ReadAsync(db, now, ct);
        if (quiz is null || stale || articles.Any(a => a.Answer is null)
            || await InterestVersions.LatestAsync(db, ct) is not [var saved, ..])
        {
            return new TryStart(TryStartKind.Unavailable);
        }

        if (text == saved.Text)
        {
            return new TryStart(TryStartKind.NothingToTry);
        }

        var key = await db.ApiKeys.AsNoTracking()
            .Select(k => new { k.Provider, k.Model, k.Status, k.InvalidReason })
            .SingleOrDefaultAsync(ct);
        if (key is null)
        {
            return new TryStart(TryStartKind.NoKey, AiErrorKinds.NoKey);
        }

        var ran = db.InterestTries.AsNoTracking().Where(t => t.QuizId == quiz.Id && t.Provider == key.Provider
            && t.Model == key.Model && t.Status == TryStatus.Ok);
        var baseline = await ran.Where(t => t.Text == saved.Text).OrderByDescending(t => t.Id).FirstOrDefaultAsync(ct);
        var same = await ran.Where(t => t.Text == text).OrderByDescending(t => t.Id).FirstOrDefaultAsync(ct);
        // A stored result needs no call, so neither the key nor the limit stands in its way.
        var free = baseline is not null && same is not null;
        if (free)
        {
            var open = await db.InterestTries.AsNoTracking()
                .Where(t => t.BaselineId != null && t.ClosedAt == null)
                .OrderByDescending(t => t.Id)
                .FirstOrDefaultAsync(ct);
            if (open is { Status: TryStatus.Ok } && open.Text == text && open.BaselineId == baseline!.Id
                && open.BaseId == baseId)
            {
                return new TryStart(TryStartKind.Shown);
            }
        }
        else
        {
            var keyError = key.Status == ApiKeyStatus.Invalid
                ? key.InvalidReason == ApiKeyInvalidReason.Unreadable ? AiErrorKinds.KeyUnreadable : AiErrorKinds.KeyInvalid
                : registry.Find(key.Provider)?.Models.Any(m => m.Enabled && m.Id == key.Model) != true
                    ? AiErrorKinds.ModelUnavailable
                    : null;
            if (keyError is not null)
            {
                return new TryStart(TryStartKind.NoKey, keyError);
            }

            if (await FreeAtAsync(now, ct) is { } freeAt)
            {
                return new TryStart(TryStartKind.LimitReached, FreeAt: freeAt);
            }
        }

        await db.InterestTries
            .Where(t => t.BaselineId != null && t.ClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ClosedAt, (DateTimeOffset?)now), ct);

        InterestTry Run(string list) => new()
        {
            QuizId = quiz.Id,
            Text = list,
            BaseId = baseId,
            CreatedAt = now,
            Provider = key.Provider,
            Model = key.Model,
        };

        var tried = Run(text);
        if (free)
        {
            // A copy of the stored result: a new row, so that what has run is never changed.
            (tried.BaselineId, tried.Status, tried.FinishedAt) = (baseline!.Id, TryStatus.Ok, now);
            tried.Picks = [.. same!.Picks];
        }
        else
        {
            await FreezeTextsAsync(quiz.Id, articles, ct);
            if (baseline is null)
            {
                baseline = Run(saved.Text);
                (baseline.Status, baseline.DueAt) = (TryStatus.Queued, now);
                db.InterestTries.Add(baseline);
                await db.SaveChangesAsync(ct);
                tried.Status = TryStatus.Waiting;
            }
            else
            {
                (tried.Status, tried.DueAt) = (TryStatus.Queued, now);
            }

            tried.BaselineId = baseline.Id;
        }

        db.InterestTries.Add(tried);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new TryStart(free ? TryStartKind.Shown : TryStartKind.Started);
    }

    /// <summary>
    /// Ends what a stopped or failed pass left behind. Only for the one worker, between its runs: nothing is in flight
    /// then.
    /// </summary>
    /// <returns>Whether there is work.</returns>
    public async Task<bool> RecoverAsync(CancellationToken ct)
    {
        // Read first: an idle app takes no write lock.
        var queued = await db.InterestTries.AsNoTracking()
            .Where(t => t.Status == TryStatus.Queued)
            .Select(t => new { t.Id, t.CalledAt, t.LockedUntil })
            .ToListAsync(ct);
        foreach (var run in queued.Where(r => r.CalledAt is not null))
        {
            // It may be paid for, so it is never made again.
            await FinishAsync(run.Id, run.LockedUntil, new TrialOutcome(null, AiErrorKinds.Abandoned, null, 0));
        }

        if (queued.Any(r => r.CalledAt is null && r.LockedUntil is not null))
        {
            await db.InterestTries
                .Where(t => t.Status == TryStatus.Queued && t.CalledAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.LockedUntil, (DateTimeOffset?)null), ct);
        }

        return queued.Count > 0;
    }

    /// <summary>
    /// Marks the one attempt of a claimed run, before the call. False when the run is not to be called: the claim is
    /// lost, or it was called before.
    /// </summary>
    public async Task<bool> MarkCalledAsync(WorkClaim claim, CancellationToken ct)
    {
        DateTimeOffset? now = time.GetDbNow();
        return await db.InterestTries
            .Where(t => t.Id == claim.Id && t.LockedUntil == claim.LeaseUntil && t.Status == TryStatus.Queued
                && t.CalledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CalledAt, now), ct) == 1;
    }

    /// <summary>
    /// Saves a run's end and, for a baseline, releases or fails the try that waits for it, in one transaction. Nothing
    /// is written when the lease is no longer <paramref name="lease"/>. Never cancelled: the answer may be paid for.
    /// </summary>
    public async Task FinishAsync(long id, DateTimeOffset? lease, TrialOutcome outcome)
    {
        var ct = CancellationToken.None;
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var run = await db.InterestTries
            .SingleOrDefaultAsync(t => t.Id == id && t.LockedUntil == lease && t.Status == TryStatus.Queued, ct);
        if (run is null)
        {
            return;
        }

        var now = time.GetDbNow();
        End(run, outcome.ErrorKind, now);
        run.Picks = [.. (outcome.Picks ?? []).Select(p => new TryPick(p.Position, p.Topic))];
        run.CostUsd = outcome.CostUsd;
        if (outcome.Usage is { } usage)
        {
            (run.InputTokens, run.OutputTokens, run.CacheReadTokens, run.CacheWriteTokens) =
                (usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheWriteTokens);
        }

        if (_neverCalled.Contains(outcome.ErrorKind))
        {
            run.CalledAt = null;
        }

        if (run.BaselineId is null)
        {
            var waiting = await db.InterestTries
                .Where(t => t.BaselineId == run.Id && t.Status == TryStatus.Waiting)
                .ToListAsync(ct);
            foreach (var tried in waiting)
            {
                if (run.Status == TryStatus.Ok)
                {
                    (tried.Status, tried.DueAt) = (TryStatus.Queued, now);
                }
                else
                {
                    End(tried, run.ErrorKind, now);
                }
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static void End(InterestTry run, string? errorKind, DateTimeOffset now)
    {
        run.Status = errorKind is null ? TryStatus.Ok : TryStatus.Failed;
        run.ErrorKind = errorKind;
        run.FinishedAt = now;
        run.DueAt = null;
        run.LockedUntil = null;
    }

    /// <summary>
    /// When a try may start again; null when it may now. A try counts when it called the model, or when it failed and
    /// the run of the saved list that was made for it did: that one has the same <c>CreatedAt</c>. A first try with its
    /// baseline counts as one.
    /// </summary>
    private async Task<DateTimeOffset?> FreeAtAsync(DateTimeOffset now, CancellationToken ct)
    {
        DateTimeOffset? since = now - _window;
        var oldestThatCounts = await db.InterestTries
            .Where(t => t.BaselineId != null)
            .Select(t => t.CalledAt ?? db.InterestTries
                .Where(b => t.Status == TryStatus.Failed && b.Id == t.BaselineId && b.BaselineId == null
                    && b.CreatedAt == t.CreatedAt)
                .Select(b => b.CalledAt)
                .FirstOrDefault())
            .Where(at => at > since)
            .OrderByDescending(at => at)
            .Skip(TriesPerDay - 1)
            .FirstOrDefaultAsync(ct);
        return oldestThatCounts + _window;
    }

    /// <summary>Gives each article the text a try sends, once. An item that was pruned leaves the excerpt.</summary>
    private async Task FreezeTextsAsync(long quiz, IReadOnlyList<QuizArticle> articles, CancellationToken ct)
    {
        var open = articles.Where(a => a.TryText is null).ToList();
        if (open.Count == 0)
        {
            return;
        }

        var ids = open.Select(a => a.ItemId).ToList();
        var prefix = Excerpt.Prefix(_textChars);
        var items = await db.Items
            .Where(i => ids.Contains(i.Id))
            .Select(i => new { i.Id, i.Author, Prefix = i.Text.Substring(0, prefix) })
            .ToDictionaryAsync(i => i.Id, ct);
        foreach (var article in open)
        {
            var item = items.GetValueOrDefault(article.ItemId);
            var text = Excerpt.Of(item?.Prefix, _textChars);
            if (text.Length < article.Excerpt.Length)
            {
                text = article.Excerpt;
            }

            var author = HtmlText.CleanText(item?.Author, _authorChars);
            var named = author.Length == 0 ? null : author;
            await db.QuizArticles
                .Where(a => a.QuizId == quiz && a.Position == article.Position)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(a => a.TryText, text).SetProperty(a => a.Author, named), ct);
        }
    }
}
