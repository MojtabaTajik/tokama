using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Schedules;

/// <summary>
/// The schedule form. Every button is a post: a quick pick, Add and Remove return the form unsaved; Save writes it.
/// The server is the only validator (the form has <c>novalidate</c>), so each message is the board's.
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

    /// <summary>ok or danger; null when there is no notice.</summary>
    public string? NoticeKind { get; private set; }

    public string? NoticeText { get; private set; }

    /// <summary>The "Next digest" box: null when it is not shown. <see cref="BoxIn"/> only in the saved state.</summary>
    public string? BoxTime { get; private set; }

    public string? BoxIn { get; private set; }

    /// <summary>What the digests cost, under the box.</summary>
    public string CostText { get; private set; } = "";

    /// <summary>
    /// The one element that takes focus after a post that did not save: <c>time-{n}</c>, <c>add</c>, <c>preset-{key}</c>,
    /// <c>zone</c>, or the group <c>days</c> or <c>times</c> when the error is the group's.
    /// </summary>
    public string? Focus { get; private set; }

    public async Task OnGetAsync(string? saved, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var row = await store.GetAsync(ct);
        await ShowCostAsync(row, ct);

        if (row is null)
        {
            SetForm(SchedulePresets.Morning.Days, SchedulePresets.Morning.Times.Select(ScheduleRules.Format), "UTC");
            return;
        }

        SetForm(row.Days, row.Times.Select(ScheduleRules.Format), row.TimeZone);
        ShowSavedBox(row, now);
        if (saved == "1" && now - row.UpdatedAt <= _savedNoticeLife)
        {
            NoticeKind = "ok";
            NoticeText = $"Saved. Your next digest is {NextDigestText.Sentence(row.NextDueAt, now, row.TimeZone)}.";
        }
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || (Days ?? []).Any(d => d is < 1 or > 7))
        {
            return BadRequest();
        }

        // The saved schedule, never the one in the form.
        await ShowCostAsync(await store.GetAsync(ct), ct);

        var days = (Days ?? []).Distinct().Order().ToList();
        var times = (Times ?? []).Select(t => t ?? "").ToList();
        var zone = TimeZone ?? "";

        if (Preset is not null)
        {
            var preset = SchedulePresets.Find(Preset);
            if (preset is null)
            {
                return BadRequest();
            }

            SetForm(preset.Days, preset.Times.Select(ScheduleRules.Format), zone);
            Focus = $"preset-{preset.Key}";
            await ShowUnsavedAsync(ct);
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
            await ShowUnsavedAsync(ct);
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
            await ShowUnsavedAsync(ct);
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
        return LocalRedirect($"{_route}?saved=1");
    }

    private async Task ShowCostAsync(Schedule? saved, CancellationToken ct) =>
        CostText = ScheduleCost.Text(
            await store.RecentCostsAsync(ct),
            saved is null ? null : ScheduleCost.RunsAMonth(saved.Days.Length, saved.Times.Length));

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

    private void ShowFailure(string? daysError, string? timesError, string? zoneError, IReadOnlySet<int> invalidTimes)
    {
        DaysError = daysError;
        TimesError = timesError;
        ZoneError = zoneError;
        InvalidTimes = invalidTimes;
        NoticeKind = "danger";
        NoticeText = "Not saved yet. Fix the marked fields.";
        // The first error in the order of the page: the days, the times, the time zone.
        Focus = daysError is not null ? "days"
            : invalidTimes.Count > 0 ? $"time-{invalidTimes.Min()}"
            : timesError is not null ? "times"
            : "zone";
    }

    /// <summary>The box for a form that was not saved: the saved line when the form equals the row, else what Save would do. None while the form is invalid.</summary>
    private async Task ShowUnsavedAsync(CancellationToken ct)
    {
        var check = ScheduleRules.Check(_days, [.. _times], ShownZone);
        if (check.Values is not { } values)
        {
            return;
        }

        var now = time.GetUtcNow();
        var row = await store.GetAsync(ct);
        if (row is not null && row.TimeZone == values.TimeZone && row.Days.SequenceEqual(values.Days) && row.Times.SequenceEqual(values.Times))
        {
            ShowSavedBox(row, now);
            return;
        }

        BoxTime = NextDigestText.Unsaved(ScheduleMath.NextDue(values.TimeZone, values.Days, values.Times, now), now, values.TimeZone);
    }

    private void ShowSavedBox(Schedule row, DateTimeOffset now)
    {
        BoxTime = NextDigestText.Box(row.NextDueAt, now, row.TimeZone);
        BoxIn = NextDigestText.In(row.NextDueAt, now, row.TimeZone);
    }
}
