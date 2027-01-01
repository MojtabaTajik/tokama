using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Interests;
using Tokama.Shared.Secrets;
using Tokama.Shared.Text;

namespace Tokama.Features.Saves.DigestNote;

/// <summary>
/// One claimed note: at most one provider call, and every write carries the lease, so the result of a run that lost its
/// claim is dropped. A failed note never touches the save.
/// </summary>
internal sealed class SaveNoteRun(
    TokamaDbContext db, IApiKeySource apiKeys, AiRegistry registry, NoteBudget budget, TimeProvider time,
    ILogger<SaveNoteRun> logger)
{
    public const int MaxAttempts = 3;

    /// <summary>
    /// Long enough for an answer of 8,000 tokens at 30 seconds per 1,000, and shorter than the lease of 5 minutes, so
    /// that a live run never loses its claim to another.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(4);

    // The cap includes the model's thinking, the answer needs about 1,000, and a cut answer is billed and not retried.
    // It costs nothing unless it is used.
    private const int _maxOutputTokens = 8000;

    private static readonly TimeSpan _retryWait = TimeSpan.FromMinutes(5);

    public async Task RunAsync(WorkClaim claim, CancellationToken stopping)
    {
        var mine = db.SaveDigestNotes.Where(n => n.SaveId == claim.Id && n.LockedUntil == claim.LeaseUntil);

        // Counted first: whatever happens after a call, one note causes at most MaxAttempts of them.
        var counted = await mine.Where(n => n.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.Attempts, n => (short)(n.Attempts + 1)), stopping);
        if (counted == 0)
        {
            await FailAsync(claim, mine, AiErrorKinds.Abandoned);
            return;
        }

        var save = await (
            from s in db.Saves
            join t in db.SaveTexts on s.Id equals t.SaveId
            where s.Id == claim.Id
            select new { s.Title, s.Kind, t.Text, t.Segments }).SingleOrDefaultAsync(stopping);
        if (save is null)
        {
            // Pruning deleted the text (a deleted save takes its note along): the reader is told why there is no note.
            await FailAsync(claim, mine, SaveDigestNote.TextRemoved);
            return;
        }

        ResolvedApiKey? key;
        try
        {
            key = await apiKeys.GetAsync(stopping);
        }
        catch (SecretUnreadableException)
        {
            // GetAsync has already marked the row where that is right.
            await FailAsync(claim, mine, AiErrorKinds.KeyUnreadable);
            return;
        }

        if (key is null)
        {
            await FailAsync(claim, mine, AiErrorKinds.NoKey);
            return;
        }

        var provider = registry.Find(key.Provider);
        var model = provider?.Models.FirstOrDefault(m => m.Enabled && m.Id == key.Model);
        if (provider is null || model is null)
        {
            await FailAsync(claim, mine, AiErrorKinds.ModelUnavailable);
            return;
        }

        var request = new AiRequest(
            model.Id,
            SaveNotePrompt.System,
            SaveNotePrompt.BuildUser(await db.CurrentInterestsAsync(stopping), save.Kind, save.Title, save.Text),
            _maxOutputTokens,
            new AiHints(CacheableSystemPrompt: true));
        // Before the call, never after: whatever happens to it, it counts.
        await budget.RecordAsync();
        AiResult result;
        try
        {
            using var timeout = new CancellationTokenSource(Budget, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token);
            try
            {
                result = await provider.CompleteAsync(request, key.Key, linked.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                throw new AiTimeoutException(provider.Id);
            }
        }
        catch (AiException e)
        {
            if (e is AiInvalidKeyException)
            {
                await apiKeys.MarkRefusedAsync(key, stopping);
            }

            var passing = e is AiRateLimitedException or AiOverloadedException or AiTimeoutException
                or AiProviderErrorException { Status: >= 500 and <= 599 };
            if (passing)
            {
                await RetryLaterAsync(claim, mine, AiErrorKinds.From(e));
            }
            else
            {
                await FailAsync(claim, mine, AiErrorKinds.From(e));
            }

            return;
        }

        var used = new Call(provider.Id, model.Id, result.Usage, AiCost.Calculate(model, result.Usage));
        var error = result.StopReason switch
        {
            AiStopReasons.MaxTokens => AiErrorKinds.AnswerTruncated,
            AiStopReasons.Refusal => AiErrorKinds.AiRefused,
            _ => null,
        };
        var answer = error is null ? SaveNoteAnswer.Read(result.Text, save.Text, save.Kind == SaveKind.Episode ? QuoteTime.Starts(save.Segments) : null) : null;
        if (answer is null)
        {
            await FailAsync(claim, mine, error ?? AiErrorKinds.BadModelAnswer, used);
            return;
        }

        await FinishAsync(mine, null, answer, used);
    }

    private async Task RetryLaterAsync(WorkClaim claim, IQueryable<SaveDigestNote> mine, string errorKind)
    {
        var attempts = await mine.Select(n => (int)n.Attempts).SingleOrDefaultAsync(CancellationToken.None);
        if (attempts >= MaxAttempts)
        {
            await FailAsync(claim, mine, errorKind);
            return;
        }

        DateTimeOffset? due = time.GetUtcNow() + (_retryWait * attempts);
        await mine.ExecuteUpdateAsync(
            s => s.SetProperty(n => n.DueAt, due).SetProperty(n => n.LockedUntil, (DateTimeOffset?)null),
            CancellationToken.None);
    }

    private async Task FailAsync(WorkClaim claim, IQueryable<SaveDigestNote> mine, string errorKind, Call? call = null)
    {
        if (await FinishAsync(mine, errorKind, null, call) > 0)
        {
            logger.NoteFailed(claim.Id, errorKind);
        }
    }

    // Not cancelled: a call that was answered is already billed. Counts are added, so that no call's cost is lost.
    private Task<int> FinishAsync(IQueryable<SaveDigestNote> mine, string? errorKind, SaveNoteAnswer? answer, Call? call)
    {
        var status = answer is null ? SaveNoteStatus.Failed : SaveNoteStatus.Ok;
        DateTimeOffset? now = time.GetUtcNow();
        return mine.ExecuteUpdateAsync(
            s =>
            {
                s.SetProperty(n => n.Status, status)
                    .SetProperty(n => n.ErrorKind, errorKind)
                    .SetProperty(n => n.DueAt, (DateTimeOffset?)null)
                    .SetProperty(n => n.LockedUntil, (DateTimeOffset?)null);
                if (answer is not null)
                {
                    var points = JsonSerializer.Serialize(answer.Points);
                    SaveVerdict? verdict = answer.Verdict;
                    s.SetProperty(n => n.Summary, answer.Summary)
                        .SetProperty(n => n.Points, points)
                        .SetProperty(n => n.Verdict, verdict)
                        .SetProperty(n => n.VerdictWhy, answer.Why);
                }

                if (call is not null)
                {
                    s.SetProperty(n => n.WrittenAt, now)
                        .SetProperty(n => n.Provider, call.Provider)
                        .SetProperty(n => n.Model, call.Model)
                        .SetProperty(n => n.InputTokens, n => n.InputTokens + call.Usage.InputTokens)
                        .SetProperty(n => n.OutputTokens, n => n.OutputTokens + call.Usage.OutputTokens)
                        .SetProperty(n => n.CacheReadTokens, n => n.CacheReadTokens + call.Usage.CacheReadTokens)
                        .SetProperty(n => n.CacheWriteTokens, n => n.CacheWriteTokens + call.Usage.CacheWriteTokens)
                        .SetProperty(n => n.CostUsd, n => n.CostUsd + call.Cost);
                }
            },
            CancellationToken.None);
    }

    private sealed record Call(string Provider, string Model, AiUsage Usage, decimal Cost);
}
