using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Notifications.Push;

/// <summary>
/// One pass: gives the newest digest to each device that has not had it, then sends to one device that is due. The
/// device's row is the queue, so nothing is sent twice and a newer digest takes the place of one that still waits.
/// </summary>
internal sealed class PushRunner(TokamaDbContext db, WorkClaimer claimer, PushSender sender, TimeProvider time)
{
    /// <summary>How long after a digest finished it is still news.</summary>
    private static readonly TimeSpan _maxAge = TimeSpan.FromHours(23);

    private static readonly TimeSpan[] _retryAfter =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    private static readonly ClaimSpec _claim = new("push_devices", "id", "next_attempt_at", "locked_until");

    /// <summary>Longer than one send can take.</summary>
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    public async Task<bool> RunAsync(CancellationToken ct)
    {
        var news = await NewsAsync(ct);
        if (news is not null)
        {
            await AddDueAsync(news, ct);
        }

        var claims = await claimer.ClaimAsync(_claim, 1, _lease, ct);
        if (claims.Count == 0)
        {
            return false;
        }

        await SendAsync(claims[0], news, ct);
        return true;
    }

    // The newest good digest, when it has picks and is recent. Null: there is nothing to tell.
    private async Task<News?> NewsAsync(CancellationToken ct)
    {
        var newest = await db.Digests.AsNoTracking()
            .Where(d => d.Status == DigestStatus.Ok)
            .OrderByDescending(d => d.StartedAt).ThenByDescending(d => d.Id)
            .Select(d => new { d.Id, d.Headline, d.FinishedAt, HasPicks = db.Picks.Any(p => p.DigestId == d.Id) })
            .FirstOrDefaultAsync(ct);
        return newest is { HasPicks: true, FinishedAt: { } finished } && finished > time.GetUtcNow() - _maxAge
            ? new News(newest.Id, newest.Headline, finished)
            : null;
    }

    // A row that is being sent is left for a later pass: the send writes its own end first.
    private Task<int> AddDueAsync(News news, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return db.PushDevices
            .Where(d => d.EndedAt == null && d.TurnedOnAt < news.FinishedAt && (d.DigestId == null || d.DigestId != news.DigestId)
                && (d.LockedUntil == null || d.LockedUntil < now))
            .ExecuteUpdateAsync(
                d => d.SetProperty(x => x.DigestId, news.DigestId)
                    .SetProperty(x => x.Attempts, 0)
                    .SetProperty(x => x.NextAttemptAt, now)
                    .SetProperty(x => x.LastError, (string?)null),
                ct);
    }

    private async Task SendAsync(WorkClaim claim, News? news, CancellationToken ct)
    {
        var device = await db.PushDevices.AsNoTracking().SingleOrDefaultAsync(d => d.Id == claim.Id, ct);
        if (device is null)
        {
            return;
        }

        if (news is null || device.DigestId != news.DigestId || device.EndedAt is not null)
        {
            await SaveAsync(device, claim, next: null, device.LastError, ct);
            return;
        }

        var result = await sender.SendAsync(
            device,
            new PushMessage("Your digest is ready", news.Headline ?? "Your picks are waiting.", $"digest-{news.DigestId}"),
            news.FinishedAt + _maxAge - time.GetUtcNow(),
            ct);
        var now = time.GetUtcNow();
        switch (result.Outcome)
        {
            case PushOutcome.Sent:
                await Row(device, claim).ExecuteUpdateAsync(
                    d => d.SetProperty(x => x.Attempts, device.Attempts + 1)
                        .SetProperty(x => x.NextAttemptAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LastSentAt, now)
                        .SetProperty(x => x.LastError, (string?)null),
                    ct);
                break;
            case PushOutcome.Gone:
                await Row(device, claim).ExecuteUpdateAsync(
                    d => d.SetProperty(x => x.EndedAt, now)
                        .SetProperty(x => x.NextAttemptAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LastError, result.Error),
                    ct);
                break;
            case PushOutcome.Retry:
                var wait = _retryAfter[Math.Min(device.Attempts, _retryAfter.Length - 1)];
                if (result.RetryAfter > wait)
                {
                    wait = result.RetryAfter.Value;
                }

                var next = wait < news.FinishedAt + _maxAge - now ? now + wait : (DateTimeOffset?)null;
                await SaveAsync(device, claim, next, result.Error, ct);
                break;
            default:
                await SaveAsync(device, claim, next: null, result.Error, ct);
                break;
        }
    }

    private Task<int> SaveAsync(PushDevice device, WorkClaim claim, DateTimeOffset? next, string? error, CancellationToken ct)
    {
        var attempts = device.Attempts + 1;
        return Row(device, claim).ExecuteUpdateAsync(
            d => d.SetProperty(x => x.Attempts, attempts)
                .SetProperty(x => x.NextAttemptAt, next)
                .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(x => x.LastError, error),
            ct);
    }

    // Nothing is written when the row changed under the send: another lease, or the device was turned on again.
    private IQueryable<PushDevice> Row(PushDevice device, WorkClaim claim) =>
        db.PushDevices.Where(d => d.Id == device.Id && d.LockedUntil == claim.LeaseUntil && d.DigestId == device.DigestId);

    private sealed record News(long DigestId, string? Headline, DateTimeOffset FinishedAt);
}
