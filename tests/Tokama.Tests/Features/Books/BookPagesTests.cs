using System.Net;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Web;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Books;

/// <summary>
/// The weekly book at the page boundary. The clock is Monday 2026-12-21 12:00 UTC; the reader's schedule is in
/// Amsterdam.
/// </summary>
public sealed class BookPagesTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _settings = "/settings/book";
    private const string _next = "/saved/next-book";
    private const string _offer = "section:has(> form[action='/settings/book'] [name='later'])";
    private const string _estimate = "A book costs an estimated";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => BooksSeed.Now;

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) =>
        new(month == 12 ? 2026 : 2027, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_book_is_turned_on_changed_turned_off_and_turned_on_with_the_old_choices()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, _settings);
        Assert.Equal("Off", page.TextOf("#book .chip"));
        Assert.Equal(0, page.Count("a[href='/settings/book']"));

        page = await PostAsync(client, ("on", "1"));
        Assert.Equal(["Tomorrow at 07:00", "Sunday at 07:00"], page.Texts(".next__time").TakeLast(2));
        Assert.Contains("No pieces yet. A book needs 2 of your own.", page.Text, StringComparison.Ordinal);
        Assert.Equal("A book has at least", page.TextOf("#book-minimum"));
        Assert.Equal(
            ["3 pieces A short book", "5 pieces About 15 minutes or more", "10 pieces A full book", "15 pieces A long book"],
            page.Texts(".books__choice"));
        Assert.Contains(
            "With fewer of your own, Tokama fills it up with the best picks from your digests, marked “picked by Tokama”. It needs 2 pieces of your own to start.",
            page.Text, StringComparison.Ordinal);
        Assert.Equal("Time zone: Amsterdam", page.TextOf("#next summary"));
        var row = await reader.SettingsAsync();
        Assert.Equal(
            (true, (short)7, new TimeOnly(7, 0), (short)5, (DateTimeOffset?)Utc(12, 27, 6), (DateTimeOffset?)Now),
            (row!.Enabled, row.DayOfWeek, row.LocalTime, row.Minimum, row.NextAt, row.OfferedAt));

        page = await PostAsync(client, ("day", "3"), ("time", "08:30"), ("minimum", "10"));
        Assert.Contains("Saved.", page.TextOf(".notice"), StringComparison.Ordinal);
        Assert.Equal("Wednesday at 08:30", page.Texts(".next__time")[^1]);
        Assert.Equal("10", page.Document.QuerySelector("input[name=minimum][checked]")!.GetAttribute("value"));
        Assert.Equal(Utc(12, 23, 7, 30), (await reader.SettingsAsync())!.NextAt);
        Assert.Equal(0, (await TodayPage.GetAsync(client, _settings)).Count(".notice"));

        await PostAsync(client, ("off", "1"));
        row = await reader.SettingsAsync();
        Assert.Equal((false, (DateTimeOffset?)null, (short)3, (short)10), (row!.Enabled, row.NextAt, row.DayOfWeek, row.Minimum));

        await PostAsync(client, ("on", "1"));
        row = await reader.SettingsAsync();
        Assert.Equal(
            (true, (short)3, new TimeOnly(8, 30), (short)10, (DateTimeOffset?)Utc(12, 23, 7, 30)),
            (row!.Enabled, row.DayOfWeek, row.LocalTime, row.Minimum, row.NextAt));
    }

    [Fact]
    public async Task The_next_time_follows_the_clock_change_and_a_save_never_cancels_a_book_that_is_due()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        // Summer time starts in Amsterdam on Sunday 2027-03-28: 07:00 is then 05:00 UTC.
        factory.Clock.SetUtcNow(Utc(3, 22, 12));
        await PostAsync(client, ("on", "1"));
        Assert.Equal(Utc(3, 28, 5), (await reader.SettingsAsync())!.NextAt);

        factory.Clock.SetUtcNow(Utc(3, 28, 6));
        await PostAsync(client, ("day", "2"), ("time", "09:00"), ("minimum", "5"));

        var row = await reader.SettingsAsync();
        Assert.Equal((Utc(3, 28, 5), (short)2), (row!.NextAt!.Value, row.DayOfWeek));
    }

    [Fact]
    public async Task What_the_form_cannot_send_is_refused_and_a_wrong_time_keeps_the_input()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, ("on", "1"));
        var before = await reader.SettingsAsync();

        foreach (var (day, minimum) in new[] { ("8", "5"), ("0", "5"), ("x", "5"), ("", "5"), ("1", "4"), ("1", "x"), ("1", "") })
        {
            var html = await client.GetStringAsync(_settings, Ct);
            using var refused = await SignInTestClient.PostFormAsync(
                client, _settings, html, ("day", day), ("time", "07:00"), ("minimum", minimum));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        foreach (var time in new[] { "", "25:00", "07:00:30" })
        {
            var page = await PostAsync(client, ("day", "2"), ("time", time), ("minimum", "15"));
            var input = page.Document.QuerySelector("#book-time")!;
            // A time field shows nothing but a time, so it comes back empty.
            Assert.Equal(("", "true"), (input.GetAttribute("value"), input.GetAttribute("aria-invalid")));
            Assert.Contains("Enter a time.", page.Text, StringComparison.Ordinal);
            Assert.Equal("2", page.Document.QuerySelector("#book-day option[selected]")!.GetAttribute("value"));
            Assert.Equal("15", page.Document.QuerySelector("input[name=minimum][checked]")!.GetAttribute("value"));
        }

        var after = await reader.SettingsAsync();
        Assert.Equal((before!.DayOfWeek, before.Minimum, before.NextAt), (after!.DayOfWeek, after.Minimum, after.NextAt));

        // "Turn off" works whatever the fields hold.
        await PostAsync(client, ("day", "x"), ("time", ""), ("off", "1"));
        Assert.False((await reader.SettingsAsync())!.Enabled);
    }

    [Theory]
    [InlineData("later")]
    [InlineData("on")]
    public async Task The_offer_comes_with_five_pieces_and_either_answer_ends_it(string answer)
    {
        var reader = await ReaderWithDigestAsync();
        for (var i = 1; i <= 4; i++)
        {
            await reader.SaveAsync($"save {i}");
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        Assert.Equal(0, (await TodayPage.GetAsync(client)).Count(_offer));

        await reader.SaveAsync("save 5");
        var page = await TodayPage.GetAsync(client);
        Assert.Contains("You saved or liked 5 pieces", page.TextOf(_offer), StringComparison.Ordinal);

        // No key yet, so no figure.
        Assert.DoesNotContain(_estimate, page.Html, StringComparison.Ordinal);
        await reader.Reader.KeyAsync();
        await reader.Reader.SqlAsync($"UPDATE api_keys SET model = 'claude-sonnet-5-6'");
        page = await TodayPage.GetAsync(client);
        Assert.Contains(_estimate, page.TextOf(_offer), StringComparison.Ordinal);

        using (var sent = await RenderedForm.SubmitAsync(client, page.Response, answer, (answer, "1")))
        {
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
            Assert.Equal(answer == "later" ? "/today" : "/settings/schedule", sent.RequestMessage!.RequestUri!.AbsolutePath);
        }

        Assert.Equal(answer == "on", (await reader.SettingsAsync())!.Enabled);
        Assert.Equal(0, (await TodayPage.GetAsync(client)).Count(_offer));

        // Turned on and off again, the offer stays answered.
        await PostAsync(client, ("on", "1"));
        await PostAsync(client, ("off", "1"));
        Assert.Equal(0, (await TodayPage.GetAsync(client)).Count(_offer));
    }

    [Fact]
    public async Task Next_book_lists_every_piece_newest_first_and_counts_those_still_there_on_the_book_day()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        using (var off = await client.GetAsync(_next, Ct))
        {
            Assert.Equal("/settings/schedule", off.RequestMessage!.RequestUri!.AbsolutePath);
        }

        await PostAsync(client, ("on", "1"));

        // Leaves on Wednesday 23 December: listed, but not in Sunday's book.
        var early = await reader.SaveAsync("old save", Now.AddDays(-26));
        var readable = await reader.SaveAsync("a save", Now.AddDays(-3), "https://slowmiles.example/a");
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {BooksSeed.LongText} WHERE save_id = {readable}");
        await reader.SaveAsync("a video", Now.AddDays(-2), kind: SaveKind.Video);
        await reader.PickAsync("<b>marked up</b>", Now.AddDays(-1), "https://site.example/x");
        await reader.SaveAsync("newest", Now);

        var page = await TodayPage.GetAsync(client, _next);

        Assert.Equal("Sunday 27 December, about 07:00", page.TextOf(".books__next-when"));
        Assert.Contains("4 of 5 pieces so far: 3 saves and 1 pick you marked Worth it.", page.Text, StringComparison.Ordinal);
        Assert.Equal(["newest", "<b>marked up</b>", "a video", "a save", "old save"], page.Texts(".row__title"));
        Assert.Equal(0, page.Count(".row__title b"));
        Assert.Equal(["Leaves on Wednesday"], page.Texts(".chip--warn"));
        Assert.Contains("“Leaves on Wednesday”: Tokama deletes", page.Text, StringComparison.Ordinal);
        Assert.Contains("Video slowmiles.example Saved on Saturday 7 min", page.Text, StringComparison.Ordinal);
        Assert.Contains("The Warm House Worth it, yesterday 1 min read", page.Text, StringComparison.Ordinal);
        Assert.Contains("4 of 5 pieces so far.", (await TodayPage.GetAsync(client, _settings)).Text, StringComparison.Ordinal);

        await reader.SaveAsync("fifth", Now.AddDays(-4));
        page = await TodayPage.GetAsync(client, _next);

        Assert.Equal("Sunday 27 December, about 07:00", page.TextOf(".books__next-when"));
        Assert.Contains("5 pieces so far: 4 saves and 1 pick you marked Worth it.", page.Text, StringComparison.Ordinal);

        factory.Clock.Advance(PageTime.DoubleTap);
        using (var removed = await TakeOutAsync(client, page, "Save", early, DrawnOf(page)))
        {
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            Assert.DoesNotContain("old save", await removed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await using var context = db.NewContext();
        Assert.True(await context.Saves.AnyAsync(s => s.Id == early, Ct));

        // Turned off, the row stays and the page is gone.
        await PostAsync(client, ("off", "1"));
        using var again = await client.GetAsync(_next, Ct);
        Assert.Equal("/settings/schedule", again.RequestMessage!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Take_out_needs_a_page_that_is_a_second_old_and_the_same_form_twice_is_no_error()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var first = await reader.SaveAsync("first", Now.AddDays(-2));
        await reader.SaveAsync("second");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, ("on", "1"));
        var page = await TodayPage.GetAsync(client, _next);
        var drawn = DrawnOf(page);

        using (var tooSoon = await TakeOutAsync(client, page, "Save", first, drawn))
        {
            Assert.Equal(HttpStatusCode.NoContent, tooSoon.StatusCode);
        }

        factory.Clock.Advance(PageTime.DoubleTap);
        using (var noTime = await TakeOutAsync(client, page, "Save", first, ""))
        {
            Assert.Equal(_next, noTime.RequestMessage!.RequestUri!.AbsolutePath);
        }

        Assert.Empty(await reader.ExclusionsAsync());

        for (var send = 0; send < 2; send++)
        {
            using var response = await TakeOutAsync(client, page, "Save", first, drawn);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(_next, response.RequestMessage!.RequestUri!.AbsolutePath);
        }

        Assert.Equal([first], (await reader.ExclusionsAsync()).Select(x => x.SourceId));
    }

    [Fact]
    public async Task A_pick_of_a_used_or_taken_out_address_does_not_say_in_your_next_book()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await reader.ExcludeAsync(BookPieceKind.Pick, await reader.PickAsync("taken out", url: "https://site.example/out"));
        await reader.UsedAsync(BookPieceKind.Save, await reader.SaveAsync("used", url: "https://site.example/used"));
        await reader.PickAsync("taken out, picked again", url: "https://site.example/out", rating: null);
        await reader.PickAsync("used, picked again", url: "https://site.example/used", rating: null);
        await reader.PickAsync("fresh", url: "https://site.example/fresh", rating: null);
        // Archived long ago, and only as a link: its page stays out all the same.
        await reader.SaveAsync("put away", BooksSeed.Now.AddDays(-40), "https://site.example/away", text: false, archived: true);
        await reader.PickAsync("put away, picked", url: "https://site.example/away", rating: null);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, ("on", "1"));

        var today = await TodayPage.GetAsync(client);

        Assert.Equal(1, today.Count("#panel-all [data-saved-label='worth_it']"));
    }

    [Fact]
    public async Task The_tab_and_in_your_next_book_show_only_while_the_book_is_on()
    {
        var reader = await ReaderWithDigestAsync();
        await reader.SaveAsync("a save");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        Assert.Equal(0, (await TodayPage.GetAsync(client, "/saved")).Count("a[href='/saved/next-book']"));
        var today = await TodayPage.GetAsync(client);
        Assert.Equal(0, today.Count("[data-saved-label]"));
        Assert.Contains("Saved", today.TextOf("#panel-all [data-feedback-saved]"), StringComparison.Ordinal);

        await PostAsync(client, ("on", "1"));

        Assert.Equal(["Saved", "Next book", "Books", "Archive"], (await TodayPage.GetAsync(client, "/saved")).Texts(".tabs__link"));
        today = await TodayPage.GetAsync(client);

        // The pick with its article can be a piece; the pruned one cannot and keeps "Saved".
        Assert.Equal(1, today.Count("#panel-all [data-saved-label='worth_it'][hidden]"));
        Assert.Equal(1, today.Count("#panel-all [data-saved-label='other']"));
    }

    [Fact]
    public async Task Switched_off_there_are_no_pages_no_menu_entry_no_tab_no_offer_and_no_label()
    {
        var reader = await ReaderWithDigestAsync();
        for (var i = 1; i <= 5; i++)
        {
            await reader.SaveAsync($"save {i}");
        }

        await using (var on = new TokamaWebFactory(db.ConnectionString))
        {
            using var turnedOn = on.CreateSignedInClient();
            await PostAsync(turnedOn, ("on", "1"));
        }

        await using var factory = new TokamaWebFactory(
            db.ConnectionString, new Dictionary<string, string?> { ["Books:Enabled"] = "false" });
        using var client = factory.CreateSignedInClient();
        foreach (var path in new[] { _settings, _next })
        {
            using var missing = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        Assert.Equal(0, (await TodayPage.GetAsync(client, "/settings/schedule")).Count("a[href='/settings/book']"));
        Assert.Equal(["Saved", "Archive"], (await TodayPage.GetAsync(client, "/saved")).Texts(".tabs__link"));
        var today = await TodayPage.GetAsync(client);
        Assert.Equal(0, today.Count(_offer));
        Assert.Equal(0, today.Count("[data-saved-label]"));
    }

    /// <summary>A digest with two picks: one with its article, one whose article was pruned.</summary>
    private async Task<BooksSeed> ReaderWithDigestAsync()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var feed = await reader.Reader.FeedAsync();
        var digest = await reader.Reader.DigestAsync(considered: 1);
        var item = await reader.Reader.ItemAsync(feed, "With article");
        await reader.Reader.SentAsync(digest, item);
        await reader.Reader.PickAsync(digest, 1, "With article", p => p.ItemId = item);
        await reader.Reader.PickAsync(digest, 2, "Pruned article");
        return reader;
    }

    private static string DrawnOf(TodayPage page) => page.Document.QuerySelector("input[name='drawn']")!.GetAttribute("value")!;

    private static Task<HttpResponseMessage> TakeOutAsync(
        HttpClient client, TodayPage page, string kind, long id, string drawn) =>
        SignInTestClient.PostFormAsync(
            client, _next + "?handler=remove", page.Html, ("kind", kind), ("id", $"{id}"), ("drawn", drawn));

    private static async Task<TodayPage> PostAsync(HttpClient client, params (string Name, string Value)[] fields)
    {
        var html = await client.GetStringAsync(_settings, Ct);
        var response = await SignInTestClient.PostFormAsync(client, _settings, html, fields);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync(Ct);
        return new TodayPage(response, page, new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page));
    }
}
