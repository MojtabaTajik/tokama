using System.Globalization;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Schedules;

/// <summary>A schedule that passed <see cref="ScheduleRules.Check"/>, as it is stored: days ascending and distinct, times ascending, whole minutes.</summary>
public sealed record ScheduleValues(string TimeZone, int[] Days, TimeOnly[] Times);

/// <summary>The outcome of <see cref="ScheduleRules.Check"/>: the values, or one message per failing field (the first failing rule of each).</summary>
internal sealed record ScheduleCheck(
    ScheduleValues? Values, string? DaysError, string? TimesError, string? TimeZoneError, IReadOnlySet<int> InvalidTimeIndexes)
{
    public bool Ok => Values is not null;
}

/// <summary>The rules for a schedule form. Pure: the server's answer, with no database and no clock.</summary>
internal static class ScheduleRules
{
    /// <summary>At most this many digests a day.</summary>
    public const int MaxTimesPerDay = 4;

    public const int MinMinutesApart = 60;

    public const string TooManyTimes = "Up to 4 times a day.";

    private const int _minutesPerDay = 24 * 60;

    /// <summary>Checks all three fields every time. <paramref name="times"/> are the raw posted strings, so a bad one can be shown back.</summary>
    public static ScheduleCheck Check(IReadOnlyList<int> days, IReadOnlyList<string?> times, string? timeZone)
    {
        var distinctDays = days.Distinct().Order().ToArray();
        var daysError = distinctDays.Length == 0 ? "Pick at least one day." : null;

        var (parsed, timesError, invalid) = CheckTimes(times);

        var zone = ScheduleMath.NormalizeTimeZone(timeZone);
        var zoneError = zone is null ? "Pick a time zone from the list." : null;

        if (daysError is null && timesError is null && zoneError is null)
        {
            return new ScheduleCheck(new ScheduleValues(zone!, distinctDays, [.. parsed.Order()]), null, null, null, invalid);
        }

        return new ScheduleCheck(null, daysError, timesError, zoneError, invalid);
    }

    private static (List<TimeOnly> Parsed, string? Error, HashSet<int> Invalid) CheckTimes(IReadOnlyList<string?> times)
    {
        var parsed = new List<TimeOnly>();
        var invalid = new HashSet<int>();
        if (times.Count == 0)
        {
            return (parsed, "Add at least one time.", invalid);
        }

        if (times.Count > MaxTimesPerDay)
        {
            return (parsed, TooManyTimes, invalid);
        }

        for (var i = 0; i < times.Count; i++)
        {
            if (TryParse(times[i], out var time))
            {
                parsed.Add(time);
            }
            else
            {
                invalid.Add(i);
            }
        }

        if (invalid.Count > 0)
        {
            return (parsed, "Enter a time, or remove this one.", invalid);
        }

        for (var i = 0; i < parsed.Count; i++)
        {
            for (var j = i + 1; j < parsed.Count; j++)
            {
                if (MinutesApart(parsed[i], parsed[j]) < MinMinutesApart)
                {
                    return (parsed, $"{Format(parsed[i])} and {Format(parsed[j])} are less than an hour apart.", [i, j]);
                }
            }
        }

        return (parsed, null, invalid);
    }

    /// <summary>The distance on the clock face, so 23:30 and 00:15 are 45 minutes apart.</summary>
    private static int MinutesApart(TimeOnly a, TimeOnly b)
    {
        var apart = Math.Abs((a.Hour * 60 + a.Minute) - (b.Hour * 60 + b.Minute));
        return Math.Min(apart, _minutesPerDay - apart);
    }

    private static bool TryParse(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time) && time.Second == 0;

    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
}
