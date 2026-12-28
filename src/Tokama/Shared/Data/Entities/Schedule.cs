using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Schedules. One row, or none while no schedule is saved. Other writers: Digests writes <c>next_due_at</c>, <c>locked_until</c> and <c>run_now_at</c>.
/// <para>
/// <c>next_due_at</c> is a UTC instant: the earliest time the next digest may start. A row is due when
/// <c>next_due_at &lt;= now</c>. With no row there are no digests.
/// </para>
/// <list type="bullet">
/// <item><b>Schedules</b> writes <c>time_zone</c>, <c>days</c>, <c>times</c>, <c>next_due_at</c> and <c>updated_at</c>,
/// and never <c>locked_until</c> or <c>run_now_at</c>. A save sets <c>next_due_at</c> to <c>ScheduleMath.NextDue</c> after now, except that a
/// row already due keeps its time, so a save never cancels a run that is due or under way.</item>
/// <item><b>Claim (Digests):</b> <c>WorkClaimer.ClaimAsync(new ClaimSpec("schedules", "id", "next_due_at",
/// "locked_until"), n, RunLease, ct)</c>. The oldest due rows go first.</item>
/// <item><b>Advance (Digests):</b> at the end of every run (ok, failed or skipped), in the run's final transaction, read
/// <c>time_zone, days, times</c> under a row lock where <c>locked_until = @leaseUntil</c> (0 rows: the lease is lost,
/// roll back and discard the run). Compute <c>ScheduleMath.NextDue</c> from that row and the clock at that moment, then
/// set <c>next_due_at</c> and <c>locked_until = NULL</c> under the same lease check. A slot that passes during the run
/// is not run again.</item>
/// <item><b>Missed runs:</b> when the worker was down or a lease ran out, <c>next_due_at</c> is in the past and the row
/// is claimed once. Its window reaches back to the last good digest. Missed slots are never replayed one by one.</item>
/// <item><b>Run now (Digests):</b> sets <c>run_now_at</c> and pulls <c>next_due_at</c> forward to now. The run that starts
/// next reads it into <c>digests.trigger</c> and clears it, so the trigger is never guessed from the due time.</item>
/// </list>
/// </summary>
public sealed class Schedule
{
    /// <summary>
    /// How long the claim of a run holds. A digest still <c>running</c> this long after it started belongs to a dead
    /// worker: the page shows it as failed, and Run now no longer waits for it.
    /// </summary>
    public static readonly TimeSpan RunLease = TimeSpan.FromMinutes(20);

    public short Id { get; set; } = 1;

    /// <summary>An IANA time zone id.</summary>
    public string TimeZone { get; set; } = "";

    /// <summary>ISO weekdays, 1 = Monday ... 7 = Sunday.</summary>
    public int[] Days { get; set; } = [];

    public TimeOnly[] Times { get; set; } = [];

    public DateTimeOffset NextDueAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>When the user asked for a run now; null when no request is waiting.</summary>
    public DateTimeOffset? RunNowAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ScheduleConfiguration : IEntityTypeConfiguration<Schedule>
{
    public void Configure(EntityTypeBuilder<Schedule> builder)
    {
        builder.ToTable("schedules", table => table.HasCheckConstraint("ck_schedules_one_row", "id = 1"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.HasIndex(x => x.NextDueAt);
    }
}
