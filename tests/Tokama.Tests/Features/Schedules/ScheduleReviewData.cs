using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Schedules;

/// <summary>
/// For <c>ReviewHost</c>, which signs in as the owner: every state of the form
/// is reached through the page's own form (the review clock stands at 2026-12-21T12:00Z).
/// <c>TOKAMA_REVIEW_SCHEDULE_DIGESTS</c> set to a number gives the owner a saved daily schedule and that many digests,
/// for the line about cost.
/// </summary>
internal static class ScheduleReviewData
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    public static async Task InsertAsync(string connectionString)
    {
        await using var db = new TestContexts(connectionString).CreateDbContext();

        if (!int.TryParse(Environment.GetEnvironmentVariable("TOKAMA_REVIEW_SCHEDULE_DIGESTS"), out var digests))
        {
            return;
        }

        if (!await db.Schedules.AnyAsync())
        {
            db.Schedules.Add(new Schedule
            {
                TimeZone = "Europe/Amsterdam",
                Days = [1, 2, 3, 4, 5, 6, 7],
                Times = [new TimeOnly(7, 0)],
                NextDueAt = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero),
                UpdatedAt = _now.AddDays(-1),
            });
        }

        await db.Digests.ExecuteDeleteAsync(); // the feeds sample has one of its own
        for (var i = 1; i <= digests; i++)
        {
            db.Digests.Add(new Tokama.Shared.Data.Entities.Digest
            {
                Status = DigestStatus.Ok,
                Trigger = DigestTrigger.Schedule,
                WindowStart = _now.AddDays(-i - 1),
                WindowEnd = _now.AddDays(-i),
                StartedAt = _now.AddDays(-i),
                FinishedAt = _now.AddDays(-i).AddMinutes(2),
                CostUsd = 0.21m,
            });
        }

        await db.SaveChangesAsync();
    }
}
