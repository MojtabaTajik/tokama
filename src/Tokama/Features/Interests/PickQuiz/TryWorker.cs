using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data;
using Tokama.Shared.Hosting;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>
/// Makes the queued runs of tries, one at a time. There is one worker and one process per database, which is why a run
/// that was called and is not finished when a pass begins can be ended: nobody is waiting for its answer.
/// </summary>
internal sealed class TryWorker(
    WorkClaimer claimer, IServiceScopeFactory scopes, TimeProvider time, ILogger<TryWorker> logger)
    : LoopWorker(scopes, time, logger)
{
    /// <summary>Longer than the time a ranking has.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(12);

    // A run that has called the model is never claimed again, whatever its lease says.
    internal static readonly ClaimSpec Claim = new(
        "interest_tries", "id", "due_at", "locked_until", "status = 'queued' AND called_at IS NULL");

    private readonly IServiceScopeFactory _scopes = scopes;

    // The reader waits on the page.
    protected override TimeSpan IdleDelay => TimeSpan.FromSeconds(3);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken ct) =>
        await RunDueAsync(ct) > 0;

    /// <summary>One pass: ends what was left behind, then claims and makes one run.</summary>
    /// <returns>The number of runs made and saved.</returns>
    internal async Task<int> RunDueAsync(CancellationToken stopping)
    {
        await using (var scope = _scopes.CreateAsyncScope())
        {
            if (!await scope.ServiceProvider.GetRequiredService<TryStore>().RecoverAsync(stopping))
            {
                return 0;
            }
        }

        if (await claimer.ClaimAsync(Claim, 1, Lease, stopping) is not [var claim])
        {
            return 0;
        }

        await using var run = _scopes.CreateAsyncScope();
        return await run.ServiceProvider.GetRequiredService<TryRun>().RunAsync(claim, stopping) ? 1 : 0;
    }
}
