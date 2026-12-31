using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Secrets;

namespace Tokama.Features.Interests.Suggest;

/// <summary>
/// One claimed request: at most one call, ever, and no retry. Its end is saved whatever happened. Scoped, one per run.
/// </summary>
internal sealed class SuggestRun(
    TokamaDbContext db, SuggestStore store, IEnumerable<IApiKeySource> keys, AiRegistry registry, TimeProvider time,
    ILogger<SuggestRun> logger)
{
    /// <summary>The time for the call, shorter than the worker's lease.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(4);

    // The cap includes the model's thinking, and a cut answer is billed. It costs nothing unless it is used.
    private const int _maxOutputTokens = 8000;
    private const string _internalError = "internal_error";

    /// <returns>False when the end could not be saved.</returns>
    public async Task<bool> RunAsync(WorkClaim claim, CancellationToken stopping)
    {
        SuggestOutcome outcome;
        try
        {
            if (await CallAsync(claim, stopping) is not { } made)
            {
                return true;
            }

            outcome = made;
        }
#pragma warning disable CA1031 // A failure of any kind must end the run.
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
#pragma warning restore CA1031
        {
            Crashed(claim.Id, ex);
            outcome = new SuggestOutcome(_internalError);
        }

        if (outcome.ErrorKind is { } errorKind)
        {
            logger.SuggestFailed(claim.Id, errorKind);
        }

        // Twice: the model call is long, so the pooled connection may have died meanwhile.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await store.FinishAsync(claim.Id, claim.LeaseUntil, outcome);
                return true;
            }
#pragma warning disable CA1031 // The next pass ends a request that was called and not saved.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Crashed(claim.Id, ex);
            }
        }

        return false;
    }

    /// <returns>Null when there is nothing to end: the claim is lost.</returns>
    private async Task<SuggestOutcome?> CallAsync(WorkClaim claim, CancellationToken stopping)
    {
        var row = await db.InterestSuggestions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == claim.Id && s.LockedUntil == claim.LeaseUntil, stopping);
        if (row is null)
        {
            return null;
        }

        var articles = await db.QuizArticles.AsNoTracking()
            .Where(a => a.QuizId == row.QuizId).OrderBy(a => a.Position).ToListAsync(stopping);
        // No articles: a new quiz took their place.
        if (articles.Count == 0 || !InterestsLayout.TryRead(row.ListText, out var saved))
        {
            return new SuggestOutcome(_internalError);
        }

        // No key source: the feature that keeps the key is off.
        if (keys.SingleOrDefault() is not { } apiKeys)
        {
            return new SuggestOutcome(_internalError);
        }

        ResolvedApiKey? key;
        try
        {
            key = await apiKeys.GetAsync(stopping);
        }
        catch (SecretUnreadableException)
        {
            return new SuggestOutcome(AiErrorKinds.KeyUnreadable);
        }

        if (key is null)
        {
            return new SuggestOutcome(AiErrorKinds.NoKey);
        }

        // Another key or model than the reader saw the price of.
        var provider = registry.Find(key.Provider);
        var model = provider?.Models.FirstOrDefault(m => m.Enabled && m.Id == key.Model);
        if (provider is null || model is null || key.Provider != row.Provider || key.Model != row.Model)
        {
            return new SuggestOutcome(AiErrorKinds.ModelUnavailable);
        }

        var request = new AiRequest(
            model.Id,
            SuggestPrompt.System,
            SuggestPrompt.BuildUser(row.ListText, articles, row.Articles),
            _maxOutputTokens,
            new AiHints(CacheableSystemPrompt: false));
        // Before the call, never after: whatever happens to it, it is not made again.
        if (!await store.MarkCalledAsync(claim, stopping))
        {
            return null;
        }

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

            return new SuggestOutcome(AiErrorKinds.From(e));
        }

        // A cut-off or unreadable answer is paid for too.
        var cost = AiCost.Calculate(model, result.Usage);
        var error = result.StopReason switch
        {
            AiStopReasons.MaxTokens => AiErrorKinds.AnswerTruncated,
            AiStopReasons.Refusal => AiErrorKinds.AiRefused,
            _ => null,
        };
        var changes = error is null ? SuggestAnswer.Read(result.Text, saved, row.Articles) : null;
        return new SuggestOutcome(
            changes is null ? error ?? AiErrorKinds.BadModelAnswer : null, changes, result.Usage, cost);
    }

    // The type and the stack only: a database message can quote the row.
    private void Crashed(long id, Exception ex) => logger.SuggestCrashed(id, ex.GetType().Name, ex.StackTrace);
}

/// <summary>Ids and fixed words only: never the interests, an article, an answer or a suggestion.</summary>
internal static partial class SuggestLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Suggestions failed: run {RunId}: {ErrorKind}")]
    public static partial void SuggestFailed(this ILogger logger, long runId, string errorKind);

    [LoggerMessage(Level = LogLevel.Error, Message = "Suggestions crashed: run {RunId}: {Failure}\n{Stack}")]
    public static partial void SuggestCrashed(this ILogger logger, long runId, string failure, string? stack);
}
