using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Hosting;

namespace Tokama.Features.Digests.Run;

/// <summary>
/// Claims the due schedule and runs it to the end, as the book worker does with a book. A run that never ends makes
/// <c>DigestWorker</c> late on <c>/health</c> after <see cref="WorkerPulse"/>'s allowance, and a restart clears it: the
/// lease has ended by then, so the next claim marks the row abandoned and runs again.
/// </summary>
internal sealed class DigestRunner(
    IServiceScopeFactory scopes, WorkClaimer claimer, ILogger<DigestRunner> logger)
{
    /// <summary>
    /// The most one run spends on the provider, waits included. Shorter than <see cref="Schedule.RunLease"/>, so a live
    /// run never loses its claim to another.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(15);

    private static readonly ClaimSpec _claim = new("schedules", "id", "next_due_at", "locked_until");

    /// <summary>Claims the schedule when it is due and no run is under way, and runs it.</summary>
    /// <returns>1 when a run was claimed, else 0.</returns>
    public async Task<int> RunDueAsync(CancellationToken stopping)
    {
        var claims = await claimer.ClaimAsync(_claim, 1, Schedule.RunLease, stopping);
        foreach (var claim in claims)
        {
            await RunOneAsync(claim, stopping);
        }

        return claims.Count;
    }

    private async Task RunOneAsync(WorkClaim claim, CancellationToken stopping)
    {
        try
        {
            // Its own scope: the catch below then logs no more than the type and the stack of what escapes the run.
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DigestRun>().RunAsync(claim, stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Shutdown: the next claim after the lease marks the run abandoned.
        }
#pragma warning disable CA1031 // The run handles its own failures; nothing that escapes may end the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var failure = ex.GetType().Name;
            logger.RunCrashed(0, failure, ex.StackTrace);
        }
    }
}
