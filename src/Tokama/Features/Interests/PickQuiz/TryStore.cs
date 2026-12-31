using Microsoft.EntityFrameworkCore;
using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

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

    /// <summary>A request for suggested changes is under way.</summary>
    Suggesting,

    /// <summary>The text doesn't open in the form, so a suggested change could not be put into it.</summary>
    NotInForm,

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

/// <summary>The stored runs that the page draws from.</summary>
/// <param name="Open">The open try, finished or not; <paramref name="Baseline"/> is its run of the saved list.</param>
/// <param name="Saved">The newest finished run of the list that is saved now.</param>
/// <param name="Number">Which of the quiz's paid tries the open one is, or how many came before it.</param>
internal sealed record TryRuns(InterestTry? Open, InterestTry? Baseline, InterestTry? Saved, int Number);

/// <summary>
/// The writes of tries, and the limit. The open try is the newest one with a baseline whose <c>ClosedAt</c> is empty.
/// </summary>
public sealed class TryStore(TokamaDbContext db, AiRegistry registry, TimeProvider time)
{
    public const int TriesPerDay = 10;

    /// <summary>A run that failed with one of these sent nothing, so it does not count and has no date of a call.</summary>
    private static readonly string[] _neverCalled =
        [AiErrorKinds.NoKey, AiErrorKinds.KeyUnreadable, AiErrorKinds.ModelUnavailable];

    private static readonly TimeSpan _window = TimeSpan.FromHours(24);

    /// <summary>
    /// What a run of this text sends. The date is the quiz's, so that two runs of one quiz read the same. For a price
    /// the articles must have gone through <see cref="QuizStore.RefreshAsync"/>; a run reads what a try stored.
    /// </summary>
    public static TrialRequest Request(
        Quiz quiz, IReadOnlyList<QuizArticle> articles, string provider, string model, string text) =>
        new(provider, model, DateOnly.FromDateTime(quiz.CreatedAt.UtcDateTime), text,
        [
            .. articles.Select(a => new TrialArticle(
                a.Position, a.Title, a.Source, a.PublishedAt, a.Excerpt, a.Author)),
        ]);

    /// <summary>
    /// Whether a run waits or is being made: of a try, or of a request for suggested changes. One at a time, and the
    /// quiz they read stays.
    /// </summary>
    public static async Task<bool> UnderWayAsync(TokamaDbContext db, CancellationToken ct) =>
        await db.InterestTries.AnyAsync(t => t.Status == TryStatus.Waiting || t.Status == TryStatus.Queued, ct)
        || await SuggestStore.UnderWayAsync(db, ct);

    /// <summary>Reads only.</summary>
    internal async Task<TryRuns> RunsAsync(long quiz, string saved, string? provider, string? model, CancellationToken ct)
    {
        var runs = db.InterestTries.AsNoTracking().Where(t => t.QuizId == quiz);
        var open = await runs.Where(t => t.BaselineId != null && t.ClosedAt == null)
            .OrderByDescending(t => t.Id)
            .FirstOrDefaultAsync(ct);
        // A finished try whose list was saved since the press has nothing left to offer, also after a later save.
        if (open is { Status: TryStatus.Ok or TryStatus.Failed }
            && (await db.Interests.Where(i => i.SavedAt >= open.CreatedAt).Select(i => i.Text).ToListAsync(ct))
                .Exists(text => InterestsLayout.SameList(open.Text, text)))
        {
            open = null;
        }

        var baseline = open is null ? null : await runs.SingleOrDefaultAsync(t => t.Id == open.BaselineId, ct);
        var ofSaved = await NewestAsync(
            runs.Where(t => t.Status == TryStatus.Ok && t.Provider == provider && t.Model == model), saved, ct);
        var upTo = open?.Id ?? long.MaxValue;
        // A stored result shown again made no call, so it is no new try.
        var number = await runs.CountAsync(
            t => t.BaselineId != null && t.Status == TryStatus.Ok && t.CalledAt != null && t.Id <= upTo, ct);
        return new TryRuns(open, baseline, ofSaved, number);
    }

    /// <summary>Why no run could use the saved key; null when one could.</summary>
    internal string? KeyError(string provider, string model, ApiKeyStatus status, ApiKeyInvalidReason? reason) =>
        status == ApiKeyStatus.Invalid
            ? reason == ApiKeyInvalidReason.Unreadable ? AiErrorKinds.KeyUnreadable : AiErrorKinds.KeyInvalid
            : registry.Find(provider)?.Models.Any(m => m.Enabled && m.Id == model) != true
                ? AiErrorKinds.ModelUnavailable
                : null;

    /// <summary>
    /// The newest of these runs whose list is this one. A text can end with or without a line end, by the view it came
    /// from, so the texts are compared here and not in the query.
    /// </summary>
    internal static async Task<InterestTry?> NewestAsync(IQueryable<InterestTry> runs, string list, CancellationToken ct)
    {
        var texts = await runs.OrderByDescending(t => t.Id).Select(t => new { t.Id, t.Text }).ToListAsync(ct);
        var match = texts.Find(t => InterestsLayout.SameList(t.Text, list));
        return match is null ? null : await runs.SingleAsync(t => t.Id == match.Id, ct);
    }

    /// <summary>The reader is done with every finished try up to <paramref name="upTo"/>. Nothing is deleted.</summary>
    public async Task CloseAsync(long upTo, CancellationToken ct)
    {
        DateTimeOffset? now = time.GetDbNow();
        await db.InterestTries
            .Where(t => t.BaselineId != null && t.ClosedAt == null && t.Id <= upTo
                && (t.Status == TryStatus.Ok || t.Status == TryStatus.Failed))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ClosedAt, now), ct);
    }

    /// <summary>
    /// Queues a try of <paramref name="text"/>, a list that passed the checks of a save, made from the version
    /// <paramref name="baseId"/>. Everything is read and written in one transaction, so that two presses can't both
    /// start.
    /// </summary>
    internal async Task<TryStart> StartAsync(long baseId, string text, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var underWay = await db.InterestTries
            .Where(t => t.BaselineId != null && (t.Status == TryStatus.Waiting || t.Status == TryStatus.Queued))
            .Select(t => t.Text)
            .FirstOrDefaultAsync(ct);
        if (underWay is not null)
        {
            return new TryStart(InterestsLayout.SameList(underWay, text) ? TryStartKind.UnderWay : TryStartKind.Busy);
        }

        if (await SuggestStore.UnderWayAsync(db, ct))
        {
            return new TryStart(TryStartKind.Suggesting);
        }

        var now = time.GetDbNow();
        var (quiz, articles, stale) = await QuizStore.ReadAsync(db, now, ct);
        if (quiz is null || stale || articles.Any(a => a.Answer is null)
            || await InterestVersions.LatestAsync(db, ct) is not [var saved, ..])
        {
            return new TryStart(TryStartKind.Unavailable);
        }

        if (InterestsLayout.SameList(text, saved.Text))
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
        var baseline = await NewestAsync(ran, saved.Text, ct);
        var same = await NewestAsync(ran, text, ct);
        // A stored result needs no call, so neither the key nor the limit stands in its way.
        var free = baseline is not null && same is not null;
        if (free)
        {
            var open = await db.InterestTries.AsNoTracking()
                .Where(t => t.BaselineId != null && t.ClosedAt == null)
                .OrderByDescending(t => t.Id)
                .FirstOrDefaultAsync(ct);
            if (open is { Status: TryStatus.Ok } && InterestsLayout.SameList(open.Text, text)
                && open.BaselineId == baseline!.Id && open.BaseId == baseId)
            {
                return new TryStart(TryStartKind.Shown);
            }
        }
        else
        {
            if (KeyError(key.Provider, key.Model, key.Status, key.InvalidReason) is { } keyError)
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
        // And with what a request for suggestions would bring back: its form, or its failure.
        await db.InterestSuggestions
            .Where(r => r.ClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ClosedAt, (DateTimeOffset?)now), ct);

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
            await QuizStore.StoreTextsAsync(db, articles, ct);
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
}
