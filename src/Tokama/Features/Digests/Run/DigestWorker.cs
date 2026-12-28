using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Hosting;

namespace Tokama.Features.Digests.Run;

/// <summary>
/// Runs the due digest and waits for it, as the book worker does, then polls again at once; once a minute when there is
/// nothing to do. A run that never ends makes this worker late on <c>/health</c> after <see cref="WorkerPulse"/>'s
/// allowance, and a restart clears it: the next claim after the lease marks the row abandoned and runs again.
/// </summary>
internal sealed class DigestWorker(
    DigestRunner runner, IServiceScopeFactory scopes, TimeProvider time, ILogger<DigestWorker> logger)
    : LoopWorker(scopes, time, logger)
{
    protected override TimeSpan IdleDelay => TimeSpan.FromSeconds(60);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken ct) =>
        await runner.RunDueAsync(ct) > 0;
}
