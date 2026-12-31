using Microsoft.EntityFrameworkCore;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Interests.Suggest;

/// <summary>What a request would be made from.</summary>
/// <param name="Articles">The quiz's articles with the picks that count: the saved list's own run, else the quiz's.</param>
/// <param name="SavedSince">The list was saved after the check and has no run of its own, so its picks are unknown.</param>
internal sealed record SuggestBasis(List<SuggestArticle> Articles, bool SavedSince)
{
    public int Wrong => Articles.Count(a => a.Picked != a.Wanted);

    public bool Offered => !SavedSince && Wrong > 0;

    /// <returns>Null when the quiz is not finished or the list does not open in the form.</returns>
    public static SuggestBasis? Of(
        Quiz quiz, IReadOnlyList<QuizArticle> articles, string list, DateTimeOffset savedAt, InterestTry? ownRun)
    {
        if (articles.Count == 0 || articles.Any(a => a.Answer is null) || !InterestsLayout.TryRead(list, out _))
        {
            return null;
        }

        var picks = ownRun?.Picks.ToDictionary(p => p.Position, p => p.Topic);
        return new SuggestBasis(
            [.. articles.Select(a => new SuggestArticle(
                a.Position,
                picks?.ContainsKey(a.Position) ?? a.Picked,
                a.Answer == true,
                picks is null ? a.Topic : picks.GetValueOrDefault(a.Position)))],
            ownRun is null && savedAt > quiz.CreatedAt);
    }
}

/// <summary>The writes of requests for suggested changes, and their limit.</summary>
public sealed class SuggestStore(TokamaDbContext db, AiRegistry registry, TryStore tries, TimeProvider time)
{
    public const int CallsPerDay = 5;

    // Longer than a short answer: the model's thinking is billed as output too.
    private const int _assumedOutputTokens = 1500;
    private const double _charsPerToken = 3.2;

    private static readonly TimeSpan _window = TimeSpan.FromHours(24);

    /// <summary>Whether a request waits or is being made.</summary>
    public static Task<bool> UnderWayAsync(TokamaDbContext db, CancellationToken ct) =>
        db.InterestSuggestions.AnyAsync(s => s.Status == TryStatus.Queued, ct);

    /// <summary>The newest request of this quiz for this list. Reads only.</summary>
    internal static async Task<InterestSuggestion?> LatestAsync(
        TokamaDbContext db, long quiz, string list, CancellationToken ct)
    {
        var rows = await db.InterestSuggestions.AsNoTracking()
            .Where(s => s.QuizId == quiz)
            .OrderByDescending(s => s.Id)
            .ToListAsync(ct);
        return rows.Find(s => InterestsLayout.SameList(s.ListText, list));
    }

    /// <summary>Whether the request was made with the answers the quiz holds now.</summary>
    internal static bool SameAnswers(InterestSuggestion row, IReadOnlyList<QuizArticle> articles) =>
        row.Articles.Count == articles.Count
        && row.Articles.All(a => articles.Any(q => q.Position == a.Position && q.Answer == a.Wanted));

    /// <summary>What a call would cost; null when the model is gone.</summary>
    internal decimal? Price(string provider, string model, string user) =>
        registry.Find(provider)?.Models.FirstOrDefault(m => m.Enabled && m.Id == model) is { } known
            ? AiCost.Calculate(known, new AiUsage(
                (int)((SuggestPrompt.System.Length + user.Length) / _charsPerToken), _assumedOutputTokens, 0, 0))
            : null;

    /// <summary>
    /// Queues a request for changes to the saved list; <paramref name="form"/> is what the reader has in the form, to
    /// bring back. Everything is read and written in one transaction, so that two presses can't both start.
    /// </summary>
    internal async Task<TryStart> StartAsync(long baseId, string form, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var underWay = await db.InterestSuggestions
            .Where(s => s.Status == TryStatus.Queued)
            .Select(s => s.FormText)
            .FirstOrDefaultAsync(ct);
        if (underWay is not null)
        {
            // With other words in the form, the wait page would lose them.
            return new TryStart(
                InterestsLayout.SameList(underWay, form) ? TryStartKind.UnderWay : TryStartKind.Suggesting);
        }

        if (await TryStore.UnderWayAsync(db, ct))
        {
            return new TryStart(TryStartKind.Busy);
        }

        var now = time.GetDbNow();
        var (quiz, articles, stale) = await QuizStore.ReadAsync(db, now, ct);
        if (quiz is null || stale || await InterestVersions.LatestAsync(db, ct) is not [var saved, ..])
        {
            return new TryStart(TryStartKind.Unavailable);
        }

        var key = await db.ApiKeys.AsNoTracking()
            .Select(k => new { k.Provider, k.Model, k.Status, k.InvalidReason })
            .SingleOrDefaultAsync(ct);
        if (key is null)
        {
            return new TryStart(TryStartKind.NoKey, AiErrorKinds.NoKey);
        }

        var ownRun = await TryStore.NewestAsync(
            db.InterestTries.AsNoTracking().Where(t => t.QuizId == quiz.Id && t.Provider == key.Provider
                && t.Model == key.Model && t.Status == TryStatus.Ok), saved.Text, ct);
        if (SuggestBasis.Of(quiz, articles, saved.Text, saved.SavedAt, ownRun) is not { Offered: true } basis)
        {
            return new TryStart(TryStartKind.Unavailable);
        }

        // A stored result needs no call, so neither the key nor the limit stands in its way.
        if (await LatestAsync(db, quiz.Id, saved.Text, ct) is { Status: TryStatus.Ok } stored
            && stored.Provider == key.Provider && stored.Model == key.Model && SameAnswers(stored, articles))
        {
            return new TryStart(TryStartKind.Shown);
        }

        if (tries.KeyError(key.Provider, key.Model, key.Status, key.InvalidReason) is { } keyError)
        {
            return new TryStart(TryStartKind.NoKey, keyError);
        }

        if (await FreeAtAsync(now, ct) is { } freeAt)
        {
            return new TryStart(TryStartKind.LimitReached, FreeAt: freeAt);
        }

        // A finished try is done with: from now on the form comes back from this request.
        await tries.CloseAsync(long.MaxValue, ct);
        await CloseAsync(ct);
        await QuizStore.StoreTextsAsync(db, articles, ct);
        db.InterestSuggestions.Add(new InterestSuggestion
        {
            QuizId = quiz.Id,
            ListText = saved.Text,
            FormText = form,
            BaseId = baseId,
            Articles = basis.Articles,
            Status = TryStatus.Queued,
            CreatedAt = now,
            DueAt = now,
            Provider = key.Provider,
            Model = key.Model,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new TryStart(TryStartKind.Started);
    }

    /// <summary>The form and a failure of the finished requests are not shown again. Their changes stay.</summary>
    public async Task CloseAsync(CancellationToken ct)
    {
        DateTimeOffset? now = time.GetDbNow();
        await db.InterestSuggestions
            .Where(s => s.ClosedAt == null && s.Status != TryStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ClosedAt, now), ct);
    }

    /// <summary>Marks one change as not wanted. Nothing happens when there is no such change.</summary>
    public async Task SkipAsync(long id, int change, CancellationToken ct)
    {
        var row = await db.InterestSuggestions.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (row is null || change < 0 || change >= row.Changes.Count)
        {
            return;
        }

        row.Changes[change] = row.Changes[change] with { Skipped = true };
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Ends what a stopped or failed pass left behind. Only for the one worker, between its runs: nothing is in flight
    /// then.
    /// </summary>
    /// <returns>Whether there is work.</returns>
    public async Task<bool> RecoverAsync(CancellationToken ct)
    {
        // Read first: an idle app takes no write lock.
        var queued = await db.InterestSuggestions.AsNoTracking()
            .Where(s => s.Status == TryStatus.Queued)
            .Select(s => new { s.Id, s.CalledAt, s.LockedUntil })
            .ToListAsync(ct);
        foreach (var run in queued.Where(r => r.CalledAt is not null))
        {
            // It may be paid for, so it is never made again.
            await FinishAsync(run.Id, run.LockedUntil, new SuggestOutcome(AiErrorKinds.Abandoned));
        }

        if (queued.Any(r => r.CalledAt is null && r.LockedUntil is not null))
        {
            await db.InterestSuggestions
                .Where(s => s.Status == TryStatus.Queued && s.CalledAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.LockedUntil, (DateTimeOffset?)null), ct);
        }

        return queued.Count > 0;
    }

    /// <summary>
    /// Marks the one attempt of a claimed request, right before the call. False when it is not to be called: the claim
    /// is lost, or it was called before.
    /// </summary>
    public async Task<bool> MarkCalledAsync(WorkClaim claim, CancellationToken ct)
    {
        DateTimeOffset? now = time.GetDbNow();
        return await db.InterestSuggestions
            .Where(s => s.Id == claim.Id && s.LockedUntil == claim.LeaseUntil && s.Status == TryStatus.Queued
                && s.CalledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CalledAt, now), ct) == 1;
    }

    /// <summary>
    /// Saves a request's end. Nothing is written when the lease is no longer <paramref name="lease"/>. Never cancelled:
    /// the answer may be paid for.
    /// </summary>
    public async Task FinishAsync(long id, DateTimeOffset? lease, SuggestOutcome outcome)
    {
        var ct = CancellationToken.None;
        db.ChangeTracker.Clear();
        var row = await db.InterestSuggestions
            .SingleOrDefaultAsync(s => s.Id == id && s.LockedUntil == lease && s.Status == TryStatus.Queued, ct);
        if (row is null)
        {
            return;
        }

        row.Status = outcome.ErrorKind is null ? TryStatus.Ok : TryStatus.Failed;
        row.ErrorKind = outcome.ErrorKind;
        row.Changes = [.. outcome.Changes ?? []];
        row.FinishedAt = time.GetDbNow();
        row.DueAt = null;
        row.LockedUntil = null;
        row.CostUsd = outcome.CostUsd;
        if (outcome.Usage is { } usage)
        {
            (row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheWriteTokens) =
                (usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheWriteTokens);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>When a call may be made again; null when it may now.</summary>
    private async Task<DateTimeOffset?> FreeAtAsync(DateTimeOffset now, CancellationToken ct)
    {
        DateTimeOffset? since = now - _window;
        var oldestThatCounts = await db.InterestSuggestions
            .Where(s => s.CalledAt > since)
            .OrderByDescending(s => s.CalledAt)
            .Select(s => s.CalledAt)
            .Skip(CallsPerDay - 1)
            .FirstOrDefaultAsync(ct);
        return oldestThatCounts + _window;
    }
}

/// <summary>What a call came to. Without <see cref="ErrorKind"/> the changes are the answer, also when there is none.</summary>
public sealed record SuggestOutcome(
    string? ErrorKind, IReadOnlyList<SuggestedChange>? Changes = null, AiUsage? Usage = null, decimal CostUsd = 0);
