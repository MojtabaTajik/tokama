using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Web;

namespace Tokama.Features.Schedules;

/// <summary>
/// The schedule page: the digest's form, and the time zone's own. Every button is a post: a quick pick, Add and Remove
/// return the form unsaved; Save writes it. The server is the only validator (the digest form has <c>novalidate</c>), so
/// each message is the board's. Other features add their line and their card through page slots.
/// </summary>
public sealed class IndexModel(
    ScheduleStore store, TimeProvider time, ILogger<IndexModel> logger) : PageModel
{
    private const string _route = "/settings/schedule";
    private static readonly TimeSpan _savedNoticeLife = TimeSpan.FromMinutes(5);

    private IReadOnlyList<int> _days = [];
    private IReadOnlyList<string> _times = [];

    [BindProperty]
    public List<int>? Days { get; set; }

    [BindProperty]
    public List<string?>? Times { get; set; }

    [BindProperty]
    public string? TimeZone { get; set; }

    [BindProperty]
    public string? Preset { get; set; }

    [BindProperty]
    public string? Add { get; set; }

    [BindProperty]
    public int? Remove { get; set; }

    public static IReadOnlyList<SchedulePreset> Presets => SchedulePresets.All;

    /// <summary>What the form shows. Rendered from these, not from model state, so a quick pick replaces what was posted.</summary>
    public IReadOnlyList<int> ShownDays => _days;

    public IReadOnlyList<string> ShownTimes => _times;

    public string ShownZone { get; private set; } = "UTC";

    /// <summary>The time zone picker, built on each call: read it once.</summary>
    internal TimeZoneList Zones => TimeZoneOptions.Build(ShownZone, time.GetUtcNow());

    public string? PressedPreset { get; private set; }

    public string? DaysError { get; private set; }

    public string? TimesError { get; private set; }

    public string? ZoneError { get; private set; }

    public IReadOnlySet<int> InvalidTimes { get; private set; } = new HashSet<int>();

    /// <summary>The kind of a notice of a save; null when there is none.</summary>
    public string? NoticeKind { get; private set; }

    public string? NoticeText { get; private set; }

    /// <summary>
    /// The notice of a digest form that cannot be saved. Apart from the others: after the time zone's save, the top card
    /// has its own.
    /// </summary>
    public string? FailureText { get; private set; }

    /// <summary>The saved schedule's next digest, in the top card. Null without a schedule.</summary>
    public string? NextTime { get; private set; }

    public string? NextIn { get; private set; }

    /// <summary>What Save would do, after a press that did not save. Null when the form is the saved one or invalid.</summary>
    public string? UnsavedText { get; private set; }

    /// <summary>Whether there is a saved schedule. Without one, the time zone is saved with the digest's form.</summary>
    public bool HasSchedule { get; private set; }

    /// <summary>The saved time zone, or the one the form would start with.</summary>
    public string SavedZone { get; private set; } = "UTC";

    /// <summary>True for the notice of the time zone's own save: it stands in the top card.</summary>
    public bool ZoneNotice { get; private set; }

    /// <summary>What the digests cost.</summary>
    public string CostText { get; private set; } = "";

    /// <summary>
    /// The one element that takes focus after a post that did not save: <c>time-{n}</c>, <c>add</c>, <c>preset-{key}</c>,
    /// <c>zone</c>, or the group <c>days</c> or <c>times</c> when the error is the group's.
    /// </summary>
    public string? Focus { get; private set; }

    public override void OnPageHandlerExecuted(PageHandlerExecutedContext context) => TypedInput.Hold(context, TempData);

    public async Task OnGetAsync(string? saved, CancellationToken ct)
    {
        var row = await LoadAsync(ct);
        if (row is null)
        {
            SetForm(SchedulePresets.Morning.Days, SchedulePresets.Morning.Times.Select(ScheduleRules.Format), "UTC");
            ShowTyped(row);
            return;
        }

        SetForm(row.Days, row.Times.Select(ScheduleRules.Format), row.TimeZone);
        var now = time.GetUtcNow();
        if (saved is "1" or "zone" && now - row.UpdatedAt <= _savedNoticeLife)
        {
            ZoneNotice = saved == "zone";
            NoticeKind = "ok";
            NoticeText = $"Saved. Your next digest is {NextDigestText.Sentence(row.NextDueAt, now, row.TimeZone)}.";
        }

        ShowTyped(row);
    }

    /// <summary>"Save time zone": the saved days and times in the posted zone.</summary>
    public async Task<IActionResult> OnPostZoneAsync(CancellationToken ct)
    {
        var row = await LoadAsync(ct);
        if (row is null)
        {
            return LocalRedirect(_route);
        }

        var times = row.Times.Select(ScheduleRules.Format).ToList();
        var check = ScheduleRules.Check(row.Days, times, TimeZone ?? "");
        if (!check.Ok)
        {
            SetForm(row.Days, times, TimeZone ?? "");
            ZoneError = check.TimeZoneError;
            Focus = "zone";
            return Page();
        }

        var due = await store.SaveAsync(check.Values!, ct);
        SchedulesLog.Saved(logger, due);
        return LocalRedirect($"{_route}?saved=zone#next");
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || (Days ?? []).Any(d => d is < 1 or > 7))
        {
            return BadRequest();
        }

        // The saved schedule, never the one in the form.
        var row = await LoadAsync(ct);

        var days = (Days ?? []).Distinct().Order().ToList();
        var times = (Times ?? []).Select(t => t ?? "").ToList();
        // The digest's form has no time zone once one is saved: the time zone's own form changes it.
        var zone = TimeZone ?? SavedZone;

        if (Preset is not null)
        {
            var preset = SchedulePresets.Find(Preset);
            if (preset is null)
            {
                return BadRequest();
            }

            SetForm(preset.Days, preset.Times.Select(ScheduleRules.Format), zone);
            Focus = $"preset-{preset.Key}";
            ShowUnsaved(row);
            return Page();
        }

        if (Add is not null)
        {
            if (times.Count < ScheduleRules.MaxTimesPerDay)
            {
                times.Add("");
                Focus = $"time-{times.Count - 1}";
            }

            SetForm(days, times, zone);
            ShowUnsaved(row);
            return Page();
        }

        if (Remove is { } index)
        {
            if (times.Count < 2 || index < 0 || index >= times.Count)
            {
                return BadRequest();
            }

            times.RemoveAt(index);
            SetForm(days, times, zone);
            Focus = "add";
            ShowUnsaved(row);
            return Page();
        }

        SetForm(days, times, zone);
        var check = ScheduleRules.Check(days, times, zone);
        if (!check.Ok)
        {
            ShowFailure(check.DaysError, check.TimesError, check.TimeZoneError, check.InvalidTimeIndexes);
            return Page();
        }

        var due = await store.SaveAsync(check.Values!, ct);
        SchedulesLog.Saved(logger, due);
        return LocalRedirect($"{_route}?saved=1#digest");
    }

    /// <summary>What every answer shows of the saved schedule: its next digest, its zone and what it costs.</summary>
    private async Task<Schedule?> LoadAsync(CancellationToken ct)
    {
        var row = await store.GetAsync(ct);
        CostText = ScheduleCost.Text(
            await store.RecentCostsAsync(ct),
            row is null ? null : ScheduleCost.RunsAMonth(row.Days.Length, row.Times.Length));
        if (row is not null)
        {
            var now = time.GetUtcNow();
            (HasSchedule, SavedZone) = (true, row.TimeZone);
            NextTime = NextDigestText.Box(row.NextDueAt, now, row.TimeZone);
            NextIn = TimeText.In(row.NextDueAt, now, row.TimeZone);
        }

        return row;
    }

    private void SetForm(IEnumerable<int> days, IEnumerable<string> times, string zone)
    {
        _days = [.. days];
        _times = [.. times];
        ShownZone = zone;
        var shape = ScheduleRules.Check(_days, [.. _times], "UTC").Values;
        PressedPreset = shape is null
            ? null
            : SchedulePresets.All.FirstOrDefault(p => p.Days.SequenceEqual(shape.Days) && p.Times.SequenceEqual(shape.Times))?.Key;
    }

    /// <summary>The digest's form as it stood when another form was pressed, if it came along.</summary>
    private void ShowTyped(Schedule? row)
    {
        if (TypedInput.Take(TempData, TypedInput.Digest) is not { } typed)
        {
            return;
        }

        var days = typed.GetValueOrDefault("days")
            .Select(d => int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out var day) ? day : 0)
            .Where(d => d is >= 1 and <= 7);
        var times = typed.GetValueOrDefault("times").Take(ScheduleRules.MaxTimesPerDay).Select(t => t ?? "");
        List<int> shownDays = [.. days.Distinct().Order()];
        List<string> shownTimes = [.. times];
        var shownZone = typed.GetValueOrDefault("timeZone") is [{ Length: > 0 } zone] ? zone : ShownZone;
        // The form already shows the saved values, or the ones a first visit starts with: nothing was typed.
        if (shownDays.SequenceEqual(_days) && shownTimes.SequenceEqual(_times) && shownZone == ShownZone)
        {
            return;
        }

        SetForm(shownDays, shownTimes, shownZone);
        ShowUnsaved(row);
        // A form that can be saved has its line from ShowUnsaved. One that cannot looks as after its own failed save, but
        // the press was in another form, so the focus does not come here.
        var check = ScheduleRules.Check(shownDays, shownTimes, shownZone);
        if (!check.Ok)
        {
            ShowFailure(check.DaysError, check.TimesError, check.TimeZoneError, check.InvalidTimeIndexes);
            Focus = null;
        }
    }

    private void ShowFailure(string? daysError, string? timesError, string? zoneError, IReadOnlySet<int> invalidTimes)
    {
        DaysError = daysError;
        TimesError = timesError;
        ZoneError = zoneError;
        InvalidTimes = invalidTimes;
        FailureText = "Not saved yet. Fix the marked fields.";
        // The first error in the order of the page: the time zone, the days, the times.
        Focus = zoneError is not null ? "zone"
            : daysError is not null ? "days"
            : invalidTimes.Count > 0 ? $"time-{invalidTimes.Min()}"
            : "times";
    }

    /// <summary>For a form that was not saved: what Save would do. Nothing while it equals the row or is invalid.</summary>
    private void ShowUnsaved(Schedule? row)
    {
        var check = ScheduleRules.Check(_days, [.. _times], ShownZone);
        if (check.Values is not { } values
            || (row is not null && row.TimeZone == values.TimeZone && row.Days.SequenceEqual(values.Days) && row.Times.SequenceEqual(values.Times)))
        {
            return;
        }

        var now = time.GetUtcNow();
        UnsavedText = NextDigestText.Unsaved(ScheduleMath.NextDue(values.TimeZone, values.Days, values.Times, now), now, values.TimeZone);
    }
}
