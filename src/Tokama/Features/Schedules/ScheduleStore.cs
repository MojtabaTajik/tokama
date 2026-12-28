using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Schedules;

/// <summary>Reads and writes the one <c>schedules</c> row, and reads what the digests cost.</summary>
public sealed class ScheduleStore(TokamaDbContext db, TimeProvider time)
{
    public Task<Schedule?> GetAsync(CancellationToken ct) => db.Schedules.AsNoTracking().SingleOrDefaultAsync(ct);

    /// <summary>What the newest ok digests cost, at most <see cref="ScheduleCost.Digests"/>.</summary>
    public Task<List<decimal>> RecentCostsAsync(CancellationToken ct) =>
        db.Digests
            .Where(d => d.Status == DigestStatus.Ok)
            .OrderByDescending(d => d.StartedAt)
            .ThenByDescending(d => d.Id)
            .Select(d => d.CostUsd)
            .Take(ScheduleCost.Digests)
            .ToListAsync(ct);

    /// <summary>The first row, unless there is one: false then, and nothing written.</summary>
    public async Task<bool> CreateAsync(ScheduleValues values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        // Asked first: the caller's transaction would not survive a refused insert.
        if (await db.Schedules.AnyAsync(ct))
        {
            return false;
        }

        var now = time.GetUtcNow();
        db.Schedules.Add(Row(values, now, ScheduleMath.NextDue(values.TimeZone, values.Days, values.Times, now)));
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Writes the schedule and sets <c>next_due_at</c> to the next slot after now, with one exception: a row that is
    /// already due (<c>next_due_at &lt;= now</c>) keeps its time, so a save never cancels a run that is due or under
    /// way. It never writes <c>locked_until</c>. Returns the next time the row is due.
    /// </summary>
    public async Task<DateTimeOffset> SaveAsync(ScheduleValues values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        var now = time.GetUtcNow();
        var next = ScheduleMath.NextDue(values.TimeZone, values.Days, values.Times, now);

        if (await UpdateAsync(values, now, next, ct) == 0)
        {
            try
            {
                db.Schedules.Add(Row(values, now, next));
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
            {
                // Two first saves raced and the other one won: update its row.
                db.ChangeTracker.Clear();
                await UpdateAsync(values, now, next, ct);
            }
        }

        return await db.Schedules.AsNoTracking().Select(s => s.NextDueAt).SingleAsync(ct);
    }

    private static Schedule Row(ScheduleValues values, DateTimeOffset now, DateTimeOffset next) => new()
    {
        TimeZone = values.TimeZone,
        Days = values.Days,
        Times = values.Times,
        NextDueAt = next,
        LockedUntil = null,
        UpdatedAt = now,
    };

    private Task<int> UpdateAsync(ScheduleValues values, DateTimeOffset now, DateTimeOffset next, CancellationToken ct) =>
        db.Schedules.ExecuteUpdateAsync(
            set => set
                .SetProperty(s => s.TimeZone, values.TimeZone)
                .SetProperty(s => s.Days, values.Days)
                .SetProperty(s => s.Times, values.Times)
                .SetProperty(s => s.UpdatedAt, now)
                .SetProperty(s => s.NextDueAt, s => s.NextDueAt <= now ? s.NextDueAt : next),
            ct);
}
