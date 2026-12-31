using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>The dates of the quiz, in the schedule's zone.</summary>
internal sealed class QuizWords(DateTimeOffset now, string? timeZone, DateTimeOffset? nextDue)
{
    private readonly string _zone = ScheduleMath.IsValidTimeZone(timeZone) ? timeZone! : "UTC";

    public static async Task<QuizWords> LoadAsync(TokamaDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var schedule = await db.Schedules.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
        return new QuizWords(now, schedule?.TimeZone, schedule?.NextDueAt);
    }

    /// <summary><c>Your next digest comes tomorrow at 07:00.</c>, or nothing when no time is known.</summary>
    public string NextDigest => nextDue is { } due && due > now
        ? $"Your next digest comes {TimeText.When(due, now, timeZone)}."
        : "";

    /// <summary><c>tomorrow at 16:40</c></summary>
    public string When(DateTimeOffset t) => TimeText.When(t, now, timeZone);

    /// <summary><c>28 Dec</c></summary>
    public string Published(DateTimeOffset t) => Local(t).ToString("d MMM", CultureInfo.InvariantCulture);

    /// <summary><c>3 November</c>, with the year when it is not this one.</summary>
    public string Date(DateTimeOffset t) => Local(t).ToString(
        Local(t).Year == Local(now).Year ? "d MMMM" : "d MMMM yyyy", CultureInfo.InvariantCulture);

    public string Checked(DateTimeOffset t) =>
        Local(t).Date == Local(now).Date ? "Checked today." : $"Checked on {Date(t)}.";

    private DateTimeOffset Local(DateTimeOffset t) => ScheduleMath.ToLocal(_zone, t);
}
