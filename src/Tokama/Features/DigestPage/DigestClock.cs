using System.Globalization;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.DigestPage;

/// <summary>Every time phrase of the page, in the reader's zone and at one moment.</summary>
internal sealed class DigestClock(string? timeZone, DateTimeOffset now)
{
    private readonly string _zone = ScheduleMath.IsValidTimeZone(timeZone) ? timeZone! : "UTC";

    /// <summary>The zone named by its city: <c>Amsterdam time</c>, <c>New York time</c>, <c>UTC</c>.</summary>
    public string Zone => _zone.Contains('/', StringComparison.Ordinal)
        ? $"{_zone[(_zone.LastIndexOf('/') + 1)..].Replace('_', ' ')} time"
        : _zone;

    /// <summary>The title of the page: <c>Monday 21 December</c></summary>
    public string Date(DateTimeOffset t) => Format(Local(t), "dddd d MMMM");

    /// <summary><c>07:02</c></summary>
    public string Clock(DateTimeOffset t) => Format(Local(t), "HH:mm");

    /// <summary>
    /// <c>today at 18:00</c>, <c>tomorrow at 07:00</c>, <c>Wednesday at 07:00</c>. Null when the time has come: the page
    /// then names no next run.
    /// </summary>
    public string? NextRun(DateTimeOffset due)
    {
        if (due <= now)
        {
            return null;
        }

        // The stored id, not _zone: TimeText says " UTC" itself when it cannot use it.
        var text = TimeText.When(due, now, timeZone);
        return text.StartsWith("on ", StringComparison.Ordinal) ? text[3..] : text;
    }

    /// <summary><c>07:02</c>, <c>Sunday at 07:02</c>, <c>12 December at 07:02</c></summary>
    public string Since(DateTimeOffset t) => DaysAgo(t) switch
    {
        0 => Clock(t),
        >= 1 and <= 6 => $"{Weekday(t)} at {Clock(t)}",
        _ => $"{DayAndMonth(t)} at {Clock(t)}",
    };

    /// <summary><c>07:00 today</c>, <c>07:00 on Sunday</c></summary>
    public string CheckedAt(DateTimeOffset t) => DaysAgo(t) switch
    {
        0 => $"{Clock(t)} today",
        >= 1 and <= 6 => $"{Clock(t)} on {Weekday(t)}",
        _ => $"{Clock(t)} on {DayAndMonth(t)}",
    };

    /// <summary><c>the digest at 07:00</c>, <c>Sunday’s digest</c>, <c>the digest of 12 December</c></summary>
    public string EarlierDigest(DateTimeOffset t) => DaysAgo(t) switch
    {
        0 => $"the digest at {Clock(t)}",
        >= 1 and <= 6 => $"{Weekday(t)}’s digest",
        _ => $"the digest of {DayAndMonth(t)}",
    };

    public bool IsToday(DateTimeOffset t) => DaysAgo(t) == 0;

    /// <summary>The day of an earlier pick: <c>Today</c>, <c>Saturday</c>, <c>12 December</c>.</summary>
    public string Day(DateTimeOffset t) => DaysAgo(t) switch
    {
        0 => "Today",
        >= 1 and <= 6 => Weekday(t),
        _ => DayAndMonth(t),
    };

    /// <summary>How old an article is: <c>5 min ago</c>, <c>2 h ago</c>, <c>3 days ago</c>, then the date.</summary>
    public string Published(DateTimeOffset t)
    {
        var age = now - t;
        if (age < TimeSpan.Zero)
        {
            return Format(Local(t), "d MMM, HH:mm");
        }

        if (age < TimeSpan.FromHours(1))
        {
            return FormattableString.Invariant($"{Math.Max(1, (int)age.TotalMinutes)} min ago");
        }

        if (age < TimeSpan.FromHours(48))
        {
            return FormattableString.Invariant($"{(int)age.TotalHours} h ago");
        }

        if (age < TimeSpan.FromDays(7))
        {
            return FormattableString.Invariant($"{(int)age.TotalDays} days ago");
        }

        var local = Local(t);
        return Format(local, local.Year == Local(now).Year ? "d MMM" : "d MMM yyyy");
    }

    private DateTimeOffset Local(DateTimeOffset t) => ScheduleMath.ToLocal(_zone, t);

    private int DaysAgo(DateTimeOffset t) =>
        DateOnly.FromDateTime(Local(now).DateTime).DayNumber - DateOnly.FromDateTime(Local(t).DateTime).DayNumber;

    private string Weekday(DateTimeOffset t) => Format(Local(t), "dddd");

    private string DayAndMonth(DateTimeOffset t) => Format(Local(t), "d MMMM");

    private static string Format(DateTimeOffset t, string format) => t.ToString(format, CultureInfo.InvariantCulture);
}
