using Microsoft.Extensions.Logging;
using Tokama.Shared.Ai;

namespace Tokama.Features.Digests.Run;

/// <summary>
/// Everything about one run's model calls that the round loop does not know: the key, the one retry of the run, the
/// run's budget and what the calls used.
/// </summary>
internal sealed class ProviderCall(
    IAiProvider provider,
    IApiKeySource apiKeys,
    TimeSpan timeout,
    TimeProvider time,
    DateTimeOffset deadline,
    ILogger logger,
    long digestId,
    Func<IReadOnlyList<AiUsage>, Task> answered,
    CancellationToken budget)
{
    private readonly List<AiUsage> _usages = [];
    private bool _retryUsed;

    /// <summary>The usage of every answered request, each to be priced on its own.</summary>
    public IReadOnlyList<AiUsage> Usages => _usages;

    /// <summary>
    /// The delegate for one <c>DigestRanking.RunAsync</c>. Its first call is round 0. Every later one is a repair round,
    /// which is only sent while a full provider timeout is left in the budget.
    /// </summary>
    public Func<AiRequest, CancellationToken, Task<AiResult>> Attempt(ResolvedApiKey key)
    {
        var calls = 0;
        return (request, ct) => SendAsync(request, key, repair: calls++ > 0, ct);
    }

    private async Task<AiResult> SendAsync(AiRequest request, ResolvedApiKey key, bool repair, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget);
        while (true)
        {
            var remaining = deadline - time.GetUtcNow();
            if (repair && remaining < timeout)
            {
                throw new AiTimeoutException(provider.Id);
            }

            try
            {
                try
                {
                    var result = await provider.CompleteAsync(request, key.Key, linked.Token);
                    _usages.Add(result.Usage);
                    await answered(_usages);
                    return result;
                }
                catch (AiInvalidKeyException)
                {
                    await apiKeys.MarkRefusedAsync(key, ct);
                    throw;
                }
                catch (AiException e) when (RetryPolicy.WaitFor(e, _retryUsed, deadline - time.GetUtcNow()) is { } wait)
                {
                    _retryUsed = true;
                    var (failure, seconds) = (e.GetType().Name, wait.TotalSeconds);
                    logger.Retrying(digestId, failure, seconds);
                    await Task.Delay(wait, time, linked.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The run's budget ran out during the call or the wait.
                throw new AiTimeoutException(provider.Id);
            }
        }
    }
}
