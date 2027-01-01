using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Books;

/// <summary>The book's card on <c>/settings/schedule</c>, beside the cards of another slice.</summary>
public sealed class ScheduleCardTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private const string _page = "/settings/schedule";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_save_of_one_card_leaves_what_the_other_two_saved()
    {
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        async Task SubmitAsync(string control, params (string, string)[] fields)
        {
            using var page = await client.GetAsync(_page, Ct);
            using var sent = await RenderedForm.SubmitAsync(client, page, control, fields);
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        }

        await SubmitAsync("on", ("on", "1"));
        await SubmitAsync("minimum", ("day", "3"), ("time", "08:30"), ("minimum", "10"));
        await SubmitAsync("days", ("days", "1"), ("days", "4"), ("times", "09:15"));
        var (schedule, book) = await RowsAsync();
        Assert.Equal(("Europe/Amsterdam", "1,4", "09:15"), (schedule.TimeZone, string.Join(',', schedule.Days), $"{schedule.Times.Single():HH:mm}"));
        Assert.Equal(((short)3, new TimeOnly(8, 30), (short)10), (book.DayOfWeek, book.LocalTime, book.Minimum));

        await SubmitAsync("timeZone", ("timeZone", "Asia/Tokyo"));
        var (moved, same) = await RowsAsync();
        Assert.Equal(("Asia/Tokyo", "1,4", "09:15"), (moved.TimeZone, string.Join(',', moved.Days), $"{moved.Times.Single():HH:mm}"));
        Assert.NotEqual(schedule.NextDueAt, moved.NextDueAt);
        Assert.Equal((book.DayOfWeek, book.LocalTime, book.Minimum, book.NextAt), (same.DayOfWeek, same.LocalTime, same.Minimum, same.NextAt));
    }

    [Fact]
    public async Task After_a_mistake_the_Kindle_part_is_open_once_with_what_was_typed()
    {
        await TestMail.ConnectAsync(db);
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await TurnOnAsync(client);
        var page = await TodayPage.GetAsync(client, _page);
        Assert.False(page.Document.QuerySelector("details#kindle")!.HasAttribute("open"));

        using var refused = await SignInTestClient.PostFormAsync(client, "/settings/book?handler=kindle", page.Html, ("address", "ada@mail.example"));
        var html = await refused.Content.ReadAsStringAsync(Ct);
        var shown = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);

        Assert.True(shown.QuerySelector("details#kindle")!.HasAttribute("open"));
        Assert.Equal("ada@mail.example", shown.QuerySelector("#kindle-address")!.GetAttribute("value"));
        Assert.Equal("kindle-address", Assert.Single(shown.QuerySelectorAll("[autofocus]")).Id);
        var again = await TodayPage.GetAsync(client, _page);
        Assert.False(again.Document.QuerySelector("details#kindle")!.HasAttribute("open"));
        Assert.Equal("", again.Document.QuerySelector("#kindle-address")!.GetAttribute("value"));
    }

    [Fact]
    public async Task What_a_press_left_behind_while_the_book_was_off_does_not_come_back()
    {
        await TestMail.ConnectAsync(db);
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        var html = await client.GetStringAsync(_page, Ct);

        // From a tab that was drawn while the book was on, and the link of an email.
        using (await SignInTestClient.PostFormAsync(client, "/settings/book", html, ("day", "2"), ("time", ""), ("minimum", "15")))
        {
        }

        using (await client.GetAsync("/settings/book?kindle=open", Ct))
        {
        }

        await TurnOnAsync(client);
        var page = await TodayPage.GetAsync(client, _page);

        Assert.Equal(0, page.Count("#book-time[aria-invalid]"));
        Assert.False(page.Document.QuerySelector("details#kindle")!.HasAttribute("open"));
    }

    // Saturday 19:00 in UTC is Sunday 08:00 in Auckland: this week's time has passed there and not in UTC.
    [Fact]
    public async Task The_next_book_line_is_in_the_time_of_the_readers_zone()
    {
        await BooksSeed.CreateAsync(db);
        await using (var context = db.NewContext())
        {
            await context.Schedules.ExecuteUpdateAsync(u => u.SetProperty(s => s.TimeZone, "Pacific/Auckland"), Ct);
        }

        await using var factory = new TokamaWebFactory(
            db.ConnectionString, clockStart: new DateTimeOffset(2026, 12, 26, 19, 0, 0, TimeSpan.Zero));
        using var client = factory.CreateSignedInClient();
        await TurnOnAsync(client);

        var page = await TodayPage.GetAsync(client, _page);

        var line = Assert.Single(page.Document.QuerySelectorAll(".next"), l => l.QuerySelector(".next__label")!.TextContent == "Next book");
        Assert.Equal("3 January 2027 at 07:00", line.QuerySelector(".next__time")!.TextContent);
    }

    [Fact]
    public async Task The_time_zones_own_save_answers_in_the_top_card()
    {
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await TurnOnAsync(client);
        var html = await client.GetStringAsync(_page, Ct);
        var before = await ScheduleAsync();

        var savedTime = $"{before.Times[0]:HH:mm}";

        using var refused = await SignInTestClient.PostFormAsync(
            client, _page + "?handler=zone", html, ("timeZone", "Mars/Olympus"),
            ("kept-digest", "days=3&times=11%3A11"), ("kept-book", "day=2&time=21%3A45&minimum=15"));
        var answer = await refused.Content.ReadAsStringAsync(Ct);
        var shown = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(answer);

        // The refused choice does not come back as the saved zone, which would read as saved.
        Assert.Empty(shown.QuerySelectorAll("#schedules-tz option[selected]"));
        Assert.NotNull(shown.QuerySelector("#schedules-tz-error"));

        Assert.True(shown.QuerySelector("#next details")!.HasAttribute("open"));
        Assert.Equal("schedules-tz", Assert.Single(shown.QuerySelectorAll("[autofocus]")).Id);
        Assert.Equal(before.UpdatedAt, (await ScheduleAsync()).UpdatedAt);
        Assert.Equal(before.TimeZone, (await ScheduleAsync()).TimeZone);

        // The refused page has the saved digest and the typed book. The digest's typed values do not turn up later.
        Assert.Equal(savedTime, shown.QuerySelector("input[name=times]")!.GetAttribute("value"));
        Assert.Equal("21:45", shown.QuerySelector("#book-time")!.GetAttribute("value"));
        var next = await TodayPage.GetAsync(client, _page);
        Assert.Equal(savedTime, next.Document.QuerySelector("input[name=times]")!.GetAttribute("value"));
        Assert.Equal("07:00", next.Document.QuerySelector("#book-time")!.GetAttribute("value"));

        using var saved = await SignInTestClient.PostFormAsync(client, _page + "?handler=zone", html, ("timeZone", "Asia/Tokyo"));
        var page = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await saved.Content.ReadAsStringAsync(Ct));

        Assert.StartsWith("Saved. Your next digest is", page.QuerySelector("#next .notice")!.TextContent.Trim(), StringComparison.Ordinal);
        Assert.Null(page.QuerySelector("#digest .notice"));
        Assert.Equal("Asia/Tokyo", (await ScheduleAsync()).TimeZone);
    }

    // The old address: emails that were sent and bookmarks have it.
    [Theory]
    [InlineData("/settings/book", true, "/settings/schedule#book")]
    [InlineData("/settings/book?kindle=open", true, "/settings/schedule#kindle")]
    [InlineData("/settings/book?kindle=open", false, "/settings/schedule#book")]
    [InlineData("/settings/book?kindle=change", true, "/settings/schedule")]
    public async Task The_books_own_address_leads_to_its_card(string address, bool on, string target)
    {
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        if (on)
        {
            await TurnOnAsync(client);
        }

        using var direct = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        direct.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");

        using var response = await direct.GetAsync(address, Ct);

        Assert.Equal((HttpStatusCode.Redirect, target), (response.StatusCode, response.Headers.Location!.OriginalString));
    }

    [Fact]
    public async Task Without_the_book_the_page_is_the_digests_and_says_nothing_of_a_book()
    {
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["Books:Enabled"] = "false" });
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, _page);

        Assert.Equal(1, page.Count(".next"));
        Assert.Equal(["digest", "next"], page.Document.QuerySelectorAll("main section.card").Select(c => c.Id!).Order());
        Assert.DoesNotContain("book", page.Document.QuerySelector("main")!.TextContent, StringComparison.OrdinalIgnoreCase);
    }

    // A browser skips autofocus when the address has a fragment, and every save lands on one.
    [Fact]
    public async Task A_mistake_right_after_a_save_still_takes_the_focus()
    {
        await BooksSeed.CreateAsync(db);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync(_page);
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on the weekly book" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Save book" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("#book$"));

        await page.Locator("#book-time").FillAsync("");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save book" }).ClickAsync();
        await Expect(page.Locator("#book-time")).ToBeFocusedAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Save digest" }).Last.ClickAsync();
        await Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("#digest$"));
        await page.Locator("input[name=times]").FillAsync("");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save digest" }).Last.ClickAsync();
        await Expect(page.Locator("input[name=times]")).ToBeFocusedAsync();
    }

    // A press loads the page again. What is typed in the other form and not saved comes back, and is still not saved.
    [Fact]
    public async Task What_is_typed_for_the_digest_stays_when_a_button_of_the_book_is_pressed()
    {
        await BooksSeed.CreateAsync(db);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        // A first visit: nothing typed, so nothing to call unsaved.
        await using (var context = db.NewContext())
        {
            await context.Schedules.ExecuteDeleteAsync(Ct);
        }

        await page.GotoAsync(_page);
        await PressAsync(page, "Turn on the weekly book");
        var line = page.Locator("#digest [role=status]");
        var notice = page.Locator("#digest .notice");
        await Expect(line).ToHaveCountAsync(0);
        await Expect(notice).ToHaveCountAsync(0);
        await PressAsync(page, "Save digest");
        var before = await ScheduleAsync();
        var times = page.Locator("input[name=times]");
        var days = page.Locator("input[name=days]");
        async Task DaysAsync(params int[] expected)
        {
            for (var day = 1; day <= 7; day++)
            {
                await Expect(days.Nth(day - 1)).ToBeCheckedAsync(new() { Checked = expected.Contains(day) });
            }
        }

        async Task TimesAsync(params string[] expected)
        {
            await Expect(times).ToHaveCountAsync(expected.Length);
            for (var i = 0; i < expected.Length; i++)
            {
                await Expect(times.Nth(i)).ToHaveValueAsync(expected[i]);
            }
        }

        // A row that was added and left blank is shown as after a failed save, and takes no focus.
        await PressAsync(page, "Add a time");
        await PressAsync(page, "Save book");
        await Expect(notice).ToHaveTextAsync("Not saved yet. Fix the marked fields.");
        await Expect(times.Nth(1)).ToHaveAttributeAsync("aria-invalid", "true");
        await Expect(page.Locator("#schedules-times-error")).ToBeVisibleAsync();
        await Expect(page.Locator("#digest [autofocus]")).ToHaveCountAsync(0);

        // A row that was added and typed in, and other days.
        await times.Nth(1).FillAsync("18:30");
        for (var day = 0; day < 7; day++)
        {
            await days.Nth(day).SetCheckedAsync(day is 1 or 3, new() { Force = true });
        }

        var first = await times.Nth(0).InputValueAsync();

        await PressAsync(page, "Save book");
        await Expect(page.Locator("#book .notice")).ToHaveTextAsync("Saved.");
        await TimesAsync(first, "18:30");
        await DaysAsync(2, 4);
        await Expect(line).ToContainTextAsync("once you save"); // not as if it were saved
        await Expect(notice).ToHaveCountAsync(0); // the line says it

        // A second press, now one that the book refuses.
        await page.Locator("#book-time").FillAsync("");
        await PressAsync(page, "Save book");
        await Expect(page.Locator("#book-time-error")).ToBeVisibleAsync();
        await TimesAsync(first, "18:30");
        await DaysAsync(2, 4);

        // A removed row stays removed.
        await PressAsync(page, page.Locator("button[name=remove]").First);
        await PressAsync(page, "Turn off the weekly book");
        await TimesAsync("18:30");
        await DaysAsync(2, 4);

        // A form that can't be saved keeps saying so.
        for (var day = 0; day < 7; day++)
        {
            await days.Nth(day).SetCheckedAsync(false, new() { Force = true });
        }

        await PressAsync(page, "Save digest");
        await Expect(notice).ToHaveTextAsync("Not saved yet. Fix the marked fields.");
        await PressAsync(page, "Turn on the weekly book");
        await Expect(notice).ToHaveTextAsync("Not saved yet. Fix the marked fields.");
        await Expect(page.Locator("#schedules-days-error")).ToHaveTextAsync("Pick at least one day.");
        await Expect(page.Locator("#digest [autofocus]")).ToHaveCountAsync(0);
        await DaysAsync();

        // The time zone's save answers in the top card, and the digest's notice stays beside it.
        await page.Locator("#next summary").ClickAsync();
        await PressAsync(page, "Save time zone");
        await Expect(page.Locator("#next .notice")).ToContainTextAsync("Saved.");
        await Expect(notice).ToHaveTextAsync("Not saved yet. Fix the marked fields.");
        await DaysAsync();

        var after = await ScheduleAsync();
        Assert.Equal((before.UpdatedAt, string.Join(',', before.Days), before.Times.Single()), (after.UpdatedAt, string.Join(',', after.Days), after.Times.Single()));

        // A visit of its own shows what is saved.
        await page.GotoAsync(_page);
        await TimesAsync(before.Times.Single().ToString("HH:mm", CultureInfo.InvariantCulture));
        await DaysAsync([.. before.Days.Select(d => (int)d)]);
        await PressAsync(page, "Save book"); // and what is saved, sent along, is not unsaved
        await Expect(line).ToHaveCountAsync(0);
        await Expect(notice).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task What_is_typed_for_the_book_stays_when_a_button_of_the_digest_or_of_the_time_zone_is_pressed()
    {
        await BooksSeed.CreateAsync(db);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync(_page);
        await PressAsync(page, "Turn on the weekly book");
        var (_, before) = await RowsAsync();
        async Task BookAsync()
        {
            await Expect(page.Locator("#book-day")).ToHaveValueAsync("3");
            await Expect(page.Locator("#book-time")).ToHaveValueAsync("21:45");
            await Expect(page.Locator("input[name=minimum][value='10']")).ToBeCheckedAsync();
            await Expect(page.Locator("#book .notice")).ToHaveTextAsync("Not saved yet. Press “Save book” to keep it.");
            await Expect(page.Locator("#book .notice")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("notice--info"));
        }

        await PressAsync(page, "Add a time"); // nothing typed for the book yet
        await Expect(page.Locator("#book .notice")).ToHaveCountAsync(0);
        await PressAsync(page, page.Locator("button[name=remove]").Last);

        await page.Locator("#book-day").SelectOptionAsync("3");
        await page.Locator("#book-time").FillAsync("21:45");
        await page.Locator("label.books__choice", new() { HasText = "10 pieces" }).ClickAsync();

        await PressAsync(page, "Add a time");
        await BookAsync();
        await PressAsync(page, page.Locator("button[name=remove]").Last);
        await BookAsync();
        await PressAsync(page, page.Locator("button[name=preset]").Nth(1));
        await BookAsync();
        await PressAsync(page, "Save digest");
        await Expect(page.Locator("#digest .notice")).ToContainTextAsync("Saved.");
        await BookAsync();
        await page.Locator("input[name=times]").First.FillAsync("");
        await PressAsync(page, "Save digest");
        await Expect(page.Locator("#digest .notice")).ToContainTextAsync("Not saved yet.");
        await BookAsync();

        // The time zone's save keeps both.
        await page.Locator("input[name=times]").First.FillAsync("05:05");
        await page.Locator("#next summary").ClickAsync();
        await page.Locator("#schedules-tz").SelectOptionAsync("Asia/Tokyo");
        await PressAsync(page, "Save time zone");
        await Expect(page.Locator("#next .notice")).ToContainTextAsync("Saved.");
        await Expect(page.Locator("input[name=times]").First).ToHaveValueAsync("05:05");
        await Expect(page.Locator("#digest [role=status]")).ToContainTextAsync("once you save");
        await BookAsync();
        Assert.NotEqual(new TimeOnly(5, 5), (await ScheduleAsync()).Times[0]);

        var (_, after) = await RowsAsync();
        Assert.Equal((before.DayOfWeek, before.LocalTime, before.Minimum), (after.DayOfWeek, after.LocalTime, after.Minimum));
    }

    // The field is the reader's own, and still: what is no form of theirs changes nothing and breaks nothing.
    [Theory]
    [InlineData("days=9&days=x&times=nonsense&minimum=x&day=&time=<b>")]
    [InlineData("%%%&=&&")]
    public async Task A_made_up_kept_field_saves_nothing_and_breaks_nothing(string kept)
    {
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await TurnOnAsync(client);
        var (schedule, book) = await RowsAsync();
        var html = await client.GetStringAsync(_page, Ct);

        using var answer = await SignInTestClient.PostFormAsync(
            client, _page, html, ("add", "1"), ("times", "07:00"), ("days", "1"), ("kept-book", kept), ("kept-digest", kept));

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        using var next = await client.GetAsync(_page, Ct);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var (same, unchanged) = await RowsAsync();
        Assert.Equal((schedule.UpdatedAt, book.DayOfWeek, book.Minimum), (same.UpdatedAt, unchanged.DayOfWeek, unchanged.Minimum));
    }

    [Fact]
    public async Task A_refused_request_leaves_no_typed_values_behind()
    {
        await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await TurnOnAsync(client);
        var html = await client.GetStringAsync(_page, Ct);

        using var refused = await SignInTestClient.PostFormAsync(
            client, _page, html, ("remove", "9"), ("times", "07:00"), ("kept-book", "day=2&time=10%3A00&minimum=15"));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var next = await TodayPage.GetAsync(client, _page);
        Assert.Equal("07:00", next.Document.QuerySelector("#book-time")!.GetAttribute("value"));
        Assert.Equal(0, next.Count("#book .notice"));
    }

    private static Task PressAsync(IPage page, string button) =>
        PressAsync(page, page.GetByRole(AriaRole.Button, new() { Name = button }).Last);

    /// <summary>Presses a button that posts its form, and waits for the page that answers.</summary>
    private static async Task PressAsync(IPage page, ILocator button)
    {
        await page.EvaluateAsync("window.before = true");
        await button.ClickAsync();
        await page.WaitForFunctionAsync("() => !window.before && document.readyState === 'complete'");
    }

    private static async Task TurnOnAsync(HttpClient client)
    {
        var html = await client.GetStringAsync(_page, Ct);
        using var on = await SignInTestClient.PostFormAsync(client, "/settings/book", html, ("on", "1"));
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
    }

    private async Task<Schedule> ScheduleAsync()
    {
        await using var context = db.NewContext();
        return await context.Schedules.AsNoTracking().SingleAsync(Ct);
    }

    private async Task<(Schedule Schedule, BookSettings Book)> RowsAsync()
    {
        await using var context = db.NewContext();
        return (await context.Schedules.AsNoTracking().SingleAsync(Ct), await context.BookSettings.AsNoTracking().SingleAsync(Ct));
    }
}
