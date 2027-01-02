using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.GitHub;
using Tokama.Shared.Versioning;

namespace Tokama.Features.Updates;

/// <summary>One round of <see cref="UpdateWorker"/>: remember the version that runs, then ask for a newer one.</summary>
internal sealed class UpdateCheck(TokamaDbContext db, GitHubReleases github, AppVersion running, TimeProvider time)
{
    private static readonly TimeSpan _between = TimeSpan.FromHours(24);

    // Two rounds at once read the clock a moment apart: the earlier one must not take the other's time for one in the
    // future. A clock that was really wrong is wrong by more.
    private static readonly TimeSpan _clockSlack = TimeSpan.FromMinutes(5);

    public async Task RunAsync(CancellationToken ct)
    {
        // A build that nobody released is never remembered, so that the way back never names it, and it never asks.
        if (!running.IsRelease)
        {
            return;
        }

        // Also when the check is off. An update to a version that the last answer did not list makes the next request due
        // at once, so that what is new in it can be read.
        var version = running.ToString();
        await db.UpdateStates
            .Where(u => u.RunningVersion != version)
            .ExecuteUpdateAsync(
                row => row.SetProperty(u => u.PreviousVersion, u => u.RunningVersion)
                    .SetProperty(u => u.RunningVersion, version)
                    .SetProperty(u => u.AskedAt, u => u.RunningVersion == null || db.Releases.Any(r => r.Version == version) ? u.AskedAt : null),
                ct);

        // The request is noted before it is made: a crash, a restart or off and on again never makes a second one.
        // Only the update above asks a second time in a day, and only once.
        var now = time.GetDbNow();
        var dueIfAskedUpTo = now - _between;
        var fromTheFuture = now + _clockSlack;
        var due = await db.UpdateStates
            .Where(u => u.CheckEnabled && (u.AskedAt == null || u.AskedAt <= dueIfAskedUpTo || u.AskedAt > fromTheFuture))
            .ExecuteUpdateAsync(row => row.SetProperty(u => u.AskedAt, now), ct);
        if (due == 0)
        {
            return;
        }

        var list = await github.ListAsync(ct);

        // Switched off while GitHub answered: the answer is dropped.
        var enabled = db.UpdateStates.Where(u => u.CheckEnabled);
        var at = time.GetDbNow();
        if (list is null)
        {
            await enabled.ExecuteUpdateAsync(row => row.SetProperty(u => u.FailedAt, at), ct);
            return;
        }

        // The row and the releases change together, or not at all.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var number = list.Releases[0].Version.ToString();
        var written = await enabled.ExecuteUpdateAsync(
            row => row.SetProperty(u => u.LatestVersion, number)
                .SetProperty(u => u.MoreReleases, list.More)
                .SetProperty(u => u.AnsweredAt, at)
                .SetProperty(u => u.FailedAt, (DateTimeOffset?)null),
            ct);
        if (written == 0)
        {
            return;
        }

        await db.Releases.ExecuteDeleteAsync(ct);
        db.Releases.AddRange(list.Releases.Select(
            r => new Release { Version = r.Version.ToString(), PublishedAt = r.PublishedAt, Notes = r.Notes }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
