using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data;
using Tokama.Shared.Hosting;

namespace Tokama.Features.Interests.Suggest;

/// <summary>
/// Makes the queued requests for suggested changes, one at a time. There is one worker and one process per database,
/// which is why a request that was called and is not finished when a pass begins can be ended: nobody is waiting for
/// its answer.
/// </summary>
internal sealed class SuggestWorker(
    WorkClaimer claimer, IServiceScopeFactory scopes, TimeProvider time, ILogger<SuggestWorker> logger)
    : LoopWorker(scopes, time, logger)
{
    /// <summary>Longer than the time a call has.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    // A request that has called the model is never claimed again, whatever its lease says.
    internal static readonly ClaimSpec Claim = new(
        "interest_suggestions", "id", "due_at", "locked_until", "status = 'queued' AND called_at IS NULL");

    private readonly IServiceScopeFactory _scopes = scopes;

    // The reader waits on the page.
    protected override TimeSpan IdleDelay => TimeSpan.FromSeconds(3);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken ct) =>
        await RunDueAsync(ct) > 0;

    /// <summary>One pass: ends what was left behind, then claims and makes one call.</summary>
    /// <returns>The number of calls made and saved.</returns>
    internal async Task<int> RunDueAsync(CancellationToken stopping)
    {
        await using (var scope = _scopes.CreateAsyncScope())
        {
            if (!await scope.ServiceProvider.GetRequiredService<SuggestStore>().RecoverAsync(stopping))
            {
                return 0;
            }
        }

        if (await claimer.ClaimAsync(Claim, 1, Lease, stopping) is not [var claim])
        {
            return 0;
        }

        await using var run = _scopes.CreateAsyncScope();
        return await run.ServiceProvider.GetRequiredService<SuggestRun>().RunAsync(claim, stopping) ? 1 : 0;
    }
}
