using System.Net;
using System.Text.RegularExpressions;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Schedules.ScheduleHtml;

namespace Tokama.Tests.Features.Schedules;

public sealed class SchedulePageTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string _amsterdam = "Europe/Amsterdam";
    private const string _saved = "/settings/schedule?saved=1#digest";

    [Fact]
    public async Task A_reader_without_a_row_gets_the_form_with_the_morning_default_and_nothing_is_written()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var html = await s.GetHtmlAsync();

        Assert.DoesNotContain("notice--", html, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], CheckedDays(html));
        Assert.Equal(["07:00"], Times(html));
        Assert.Equal("UTC", SelectedZone(html));
        Assert.Equal("morning", PressedPreset(html));
        Assert.Null(BoxTime(html));
        // One script, and it only carries typed input along: the page works without it.
        Assert.Equal(["<script src=\"/_content/Tokama/shared/keep-typed.js\" defer>"], Regex.Matches(html, "<script[^>]*>").Select(m => m.Value));
        Assert.Null(BoxIn(html));
        Assert.Matches("<form id=\"schedules-digest\"[^>]* novalidate", html);
        Assert.DoesNotContain(" required", html, StringComparison.Ordinal);
        Assert.Equal(0, Autofocus(html));
        Assert.Null(await s.RowAsync());
    }

    [Fact]
    public async Task Without_a_schedule_the_time_zone_is_open_and_says_what_saves_it()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var html = WebUtility.HtmlDecode(await s.GetHtmlAsync());

        Assert.Matches("<details class=\"disclosure\" open", html);
        Assert.Contains("Saved with “Save digest”.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Save time zone", html, StringComparison.Ordinal);
        Assert.Contains("form=\"schedules-digest\"", ZoneSelect(html), StringComparison.Ordinal);

        await s.SaveAsync("1234567", ["07:00"], _amsterdam);
        var saved = WebUtility.HtmlDecode(await s.GetHtmlAsync());
        Assert.DoesNotContain("Saved with", saved, StringComparison.Ordinal);
        Assert.Contains("Save time zone", saved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_cost_comes_from_the_newest_ten_ok_digests_of_the_reader_and_the_saved_schedule()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        var now = s.Factory.Clock.GetUtcNow();
        async Task SeedAsync(DigestStatus status, int hoursAgo, decimal cost)
        {
            await using var context = db.NewContext();
            context.Digests.Add(new Tokama.Shared.Data.Entities.Digest
            {
                Status = status,
                Trigger = DigestTrigger.Schedule,
                WindowStart = now.AddHours(-hoursAgo - 1),
                WindowEnd = now.AddHours(-hoursAgo),
                StartedAt = now.AddHours(-hoursAgo),
                CostUsd = cost,
            });
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal("What your digests cost appears here after the first one.", CostText(await s.GetHtmlAsync()));

        for (var i = 1; i <= 10; i++)
        {
            await SeedAsync(DigestStatus.Ok, i, 0.10m);
        }

        await SeedAsync(DigestStatus.Ok, 11, 40m); // the eleventh
        await SeedAsync(DigestStatus.Failed, 1, 40m);
        const string each = "Your last 10 digests cost about $0.10 each.";
        Assert.Equal(each, CostText(await s.GetHtmlAsync())); // no saved schedule yet

        await s.SaveAsync("1234567", ["07:00"], _amsterdam);

        var saved = each + " At your saved schedule that is about $3 a month."
            + " Running digests less often saves less than it seems: each digest then has more to read.";
        Assert.Equal(saved, CostText(await s.GetHtmlAsync()));
        // A form that is not saved changes nothing.
        Assert.Equal(saved, CostText(await s.PostHtmlAsync([.. ScheduleSession.Form("7", ["07:00"], _amsterdam), ("add", "1")])));
    }

    [Fact]
    public async Task The_first_save_writes_the_row_and_the_page_says_when_the_next_digest_is()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var location = await s.SaveAsync("1234567", ["07:00"], _amsterdam);

        Assert.Equal(_saved, location);
        var row = await s.RowAsync();
        Assert.NotNull(row);
        Assert.Equal(_amsterdam, row.TimeZone);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], row.Days);
        Assert.Equal([new TimeOnly(7, 0)], row.Times);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero), row.NextDueAt);
        Assert.Equal(s.Factory.Clock.GetUtcNow(), row.UpdatedAt);
        Assert.Null(row.LockedUntil);

        var html = await s.GetHtmlAsync(location);
        Assert.Contains("Saved. Your next digest is tomorrow at 07:00.", html, StringComparison.Ordinal);
        Assert.Equal("Tomorrow at 07:00", BoxTime(html));
        Assert.Equal("in 18 hours", BoxIn(html));

        s.Factory.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.DoesNotContain("Saved.", await s.GetHtmlAsync(location), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_again_computes_the_next_digest_from_the_new_values()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);
        s.Factory.Clock.Advance(TimeSpan.FromHours(1));   // Monday 14:00 in Amsterdam

        var location = await s.SaveAsync("12345", ["07:00", "18:00"], _amsterdam);

        var row = await s.RowAsync();
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.Zero), row!.NextDueAt);
        Assert.Equal(s.Factory.Clock.GetUtcNow(), row.UpdatedAt);
        var html = await s.GetHtmlAsync(location);
        Assert.Equal("Today at 18:00", BoxTime(html));
        Assert.Equal("in 4 hours", BoxIn(html));
    }

    [Fact]
    public async Task A_new_time_zone_moves_the_next_digest()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);

        await s.SaveAsync("1234567", ["07:00"], " america/new_york ");

        var row = await s.RowAsync();
        Assert.Equal("America/New_York", row!.TimeZone);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero), row.NextDueAt);
    }

    [Fact]
    public async Task The_saved_zone_is_selected_and_the_rest_of_the_list_is_there()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);

        var html = await s.GetHtmlAsync();

        Assert.Equal(1, Count(html, $"<option value=\"{_amsterdam}\" selected"));
        Assert.Equal(_amsterdam, SelectedZone(html));
        Assert.Contains("<option value=\"Asia/Tokyo\"", html, StringComparison.Ordinal);
        Assert.Contains("<optgroup label=\"Europe\">", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<datalist", html, StringComparison.Ordinal);
        Assert.DoesNotContain("list=\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_old_zone_name_from_a_browser_is_kept()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        await s.SaveAsync("1234567", ["07:00"], "Asia/Calcutta");

        Assert.Equal("Asia/Calcutta", (await s.RowAsync())!.TimeZone);
        var shown = SelectedZone(await s.GetHtmlAsync());
        Assert.Equal("Asia/Calcutta", shown);
        await s.SaveAsync("1234567", ["07:00"], shown!);
        Assert.Equal("Asia/Calcutta", (await s.RowAsync())!.TimeZone);
    }

    [Fact]
    public async Task A_save_with_errors_shows_every_message_and_writes_nothing()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);
        var before = await s.RowAsync();

        var html = await s.PostHtmlAsync(ScheduleSession.Form("", ["07:00", "07:30"], "Mars/Olympus"));

        Assert.Contains("Not saved yet. Fix the marked fields.", html, StringComparison.Ordinal);
        Assert.Contains("Pick at least one day.", html, StringComparison.Ordinal);
        Assert.Contains("07:00 and 07:30 are less than an hour apart.", html, StringComparison.Ordinal);
        Assert.Contains("Pick a time zone from the list.", html, StringComparison.Ordinal);
        Assert.Equal(2, Inputs(html, "times").Count(t => Attr(t, "aria-invalid") == "true"));
        Assert.Equal("true", Attr(ZoneSelect(html), "aria-invalid"));
        Assert.Null(SelectedZone(html));
        Assert.DoesNotContain("Olympus", html, StringComparison.Ordinal);
        Assert.Equal("Tomorrow at 07:00", BoxTime(html));
        Assert.Null(Unsaved(html));
        Assert.Equal(1, Autofocus(html)); // on the time zone, the first error of the page
        Assert.Contains(" autofocus=", ZoneSelect(html), StringComparison.Ordinal);
        var after = await s.RowAsync();
        Assert.Equal(before!.UpdatedAt, after!.UpdatedAt);
        Assert.Equal(before.NextDueAt, after.NextDueAt);
        Assert.Equal(before.Days, after.Days);
        Assert.Equal(before.Times, after.Times);
        Assert.Equal(before.TimeZone, after.TimeZone);
    }

    [Fact]
    public async Task Too_many_times_and_an_empty_time_are_refused()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var five = await s.PostHtmlAsync(ScheduleSession.Form("1234567", ["07:00", "09:00", "11:00", "13:00", "15:00"], _amsterdam));
        var empty = await s.PostHtmlAsync(ScheduleSession.Form("1234567", ["07:00", ""], _amsterdam));

        Assert.Contains("Up to 4 times a day.", five, StringComparison.Ordinal);
        Assert.Contains("Enter a time, or remove this one.", empty, StringComparison.Ordinal);
        Assert.Equal("true", Attr(Inputs(empty, "times")[1], "aria-invalid"));
        Assert.Null(await s.RowAsync());
    }

    [Fact]
    public async Task A_quick_pick_fills_the_form_without_saving()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var html = await s.PostHtmlAsync(("preset", "weekdays"), ("timeZone", _amsterdam));

        Assert.Equal([1, 2, 3, 4, 5], CheckedDays(html));
        Assert.Equal(["07:00", "18:00"], Times(html));
        Assert.Equal("weekdays", PressedPreset(html));
        Assert.Equal("Next digest: today at 18:00, once you save.", Unsaved(html));
        Assert.Null(BoxTime(html));
        Assert.Null(await s.RowAsync());
        Assert.DoesNotContain("Not saved yet", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_quick_pick_that_equals_the_saved_row_promises_nothing_new()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);

        var html = await s.PostHtmlAsync(("preset", "morning"), ("timeZone", _amsterdam));

        Assert.Equal("Tomorrow at 07:00", BoxTime(html));
        Assert.Equal("in 18 hours", BoxIn(html));
        Assert.Null(Unsaved(html));
    }

    [Fact]
    public async Task Add_and_remove_change_the_list_and_move_the_focus()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var added = await s.PostHtmlAsync([.. ScheduleSession.Form("1234567", ["07:00"], _amsterdam), ("add", "1")]);

        Assert.Equal(["07:00", ""], Times(added));
        Assert.Equal(1, Autofocus(added));
        Assert.Contains("autofocus", Inputs(added, "times")[1], StringComparison.Ordinal);
        Assert.Null(Unsaved(added));   // the empty time is invalid, so nothing is promised

        var four = await s.PostHtmlAsync([.. ScheduleSession.Form("1234567", ["07:00", "09:00", "11:00", "13:00"], _amsterdam), ("add", "1")]);
        Assert.Equal(4, Times(four).Count);
        Assert.DoesNotContain("Add a time", four, StringComparison.Ordinal);
        Assert.Equal(0, Autofocus(four));

        var removed = await s.PostHtmlAsync([.. ScheduleSession.Form("1234567", ["07:00", "18:00"], _amsterdam), ("remove", "0")]);
        Assert.Equal(["18:00"], Times(removed));
        Assert.DoesNotContain("name=\"remove\"", removed, StringComparison.Ordinal);
        Assert.Equal(1, Autofocus(removed));
        Assert.Matches("<button[^>]*name=\"add\"[^>]*autofocus", removed);

        var picked = await s.PostHtmlAsync(("preset", "sundays"), ("timeZone", _amsterdam));
        Assert.Equal(1, Autofocus(picked));
        Assert.Matches("<button[^>]*value=\"sundays\"[^>]*autofocus", picked);
        Assert.Null(await s.RowAsync());
    }

    [Theory]
    [InlineData("remove", "5")]
    [InlineData("remove", "-1")]
    [InlineData("remove", "x")]
    [InlineData("preset", "hourly")]
    [InlineData("days", "9")]
    [InlineData("days", "0")]
    [InlineData("days", "x")]
    public async Task A_crafted_post_gets_400_and_writes_nothing(string name, string value)
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var response = await s.PostAsync([.. ScheduleSession.Form("1", ["07:00", "18:00"], _amsterdam), (name, value)]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await s.RowAsync());
    }

    [Fact]
    public async Task Removing_the_only_time_gets_400()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var response = await s.PostAsync([.. ScheduleSession.Form("1", ["07:00"], _amsterdam), ("remove", "0")]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Enter_in_a_field_submits_Save_not_a_quick_pick()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var page = await s.GetHtmlAsync();
        var html = page[page.IndexOf("<main", StringComparison.Ordinal)..];

        var firstSubmit = Regex.Match(html, "<button[^>]*type=\"submit\"[^>]*>").Value;
        Assert.Contains("Save digest", html[html.IndexOf(firstSubmit, StringComparison.Ordinal)..][..200], StringComparison.Ordinal);
        Assert.Null(Attr(firstSubmit, "name"));
    }

    [Fact]
    public async Task The_settings_menu_has_Schedule_and_the_feature_switch_removes_it()
    {
        await using var on = await ScheduleSession.StartAsync(db);
        await using var off = await ScheduleSession.StartAsync(db, new Dictionary<string, string?> { ["Schedules:Enabled"] = "false", ["ApiKeys:Enabled"] = "false", ["Books:Enabled"] = "false", ["Digests:Enabled"] = "false", ["Saves:Enabled"] = "false" });   // API key would be the first entry left

        var withFeature = await on.GetHtmlAsync();
        var without = await off.GetHtmlAsync("/settings/account");
        var page = await off.Client.GetAsync(ScheduleSession.Page, TestContext.Current.CancellationToken);

        Assert.Contains("<a aria-current=\"page\" class=\"subnav__link\" href=\"/settings/schedule\">", withFeature, StringComparison.Ordinal);
        Assert.Equal("/settings/schedule", HeaderSettingsHref(withFeature));
        Assert.Equal("/settings/notifications", HeaderSettingsHref(without)); // the first settings entry left
        Assert.DoesNotContain("/settings/schedule", without, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
    }

    [Fact]
    public async Task A_saved_notice_without_a_row_is_not_shown()
    {
        await using var s = await ScheduleSession.StartAsync(db);

        var html = await s.GetHtmlAsync("/settings/schedule?saved=1");

        Assert.DoesNotContain("Saved.", html, StringComparison.Ordinal);
    }

    // A third writer holds the row's key, so both saves find no row and both insert: one of them is refused.
    [Fact]
    public async Task Two_first_saves_at_once_leave_one_row()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.GetHtmlAsync(); // sets the antiforgery cookie, so that the two posts share one
        Task<string>[] saves;
        await using (var holder = db.NewContext())
        await using (var held = await holder.Database.BeginTransactionAsync(Ct))
        {
            holder.Schedules.Add(new Schedule { TimeZone = _amsterdam, Days = [1], Times = [new(7, 0)] });
            await holder.SaveChangesAsync(Ct);
            saves = [s.SaveAsync("1234567", ["08:00"], _amsterdam), s.SaveAsync("1234567", ["09:00"], _amsterdam)];
            await db.WaitForWritersAsync(2);

            await held.RollbackAsync(Ct);
        }

        Assert.Equal([_saved, _saved], await Task.WhenAll(saves));
        Assert.Single((await s.RowAsync())!.Times);
    }

    [Fact]
    public async Task A_reader_with_four_times_can_save_four_other_times()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00", "11:00", "15:00", "19:00"], _amsterdam);

        var location = await s.SaveAsync("1234567", ["08:00", "12:00", "16:00", "20:00"], _amsterdam);

        Assert.Equal(_saved, location);
        Assert.Equal([new TimeOnly(8, 0), new TimeOnly(12, 0), new TimeOnly(16, 0), new TimeOnly(20, 0)], (await s.RowAsync())!.Times);
    }

    [Fact]
    public async Task A_row_due_exactly_now_is_due_and_keeps_its_time()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);
        var now = s.Factory.Clock.GetUtcNow();
        await s.SetAsync(now);   // what "Run now" writes

        await s.SaveAsync("12345", ["09:00"], _amsterdam);

        Assert.Equal(now, (await s.RowAsync())!.NextDueAt);
    }

    [Fact]
    public async Task A_row_that_is_due_stays_due_when_the_reader_saves_other_times()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], _amsterdam);
        var due = s.Factory.Clock.GetUtcNow().AddMinutes(-1);
        await s.SetAsync(due);

        var location = await s.SaveAsync("12345", ["09:00"], _amsterdam);

        Assert.Equal(due, (await s.RowAsync())!.NextDueAt);
        var html = await s.GetHtmlAsync(location);
        Assert.Contains("Saved. Your next digest is due now.", html, StringComparison.Ordinal);
        Assert.Equal("Due now", BoxTime(html));
        Assert.Null(BoxIn(html));
    }

    /// <summary>Where the header's Settings tab goes: the first link of the settings menu.</summary>
    private static string HeaderSettingsHref(string html) =>
        Regex.Match(html, "<a[^>]*href=\"(/settings/[a-z-]+)\"[^>]*>(?:(?!</a>).)*<span>Settings</span></a>").Groups[1].Value;
}
