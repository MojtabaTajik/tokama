using System.Net;
using Microsoft.Playwright;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Books;

/// <summary>
/// What the Saved page asks before it archives a page of the next book. The clock is Monday 2026-12-21 13:00 in
/// Amsterdam, and the book comes on Sundays at 07:00.
/// </summary>
public sealed class ArchiveQuestionTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private const string _sunday = "It won’t go into this Sunday’s book. Move it back before then and it’s in again.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => BooksSeed.Now;

    private async Task<BooksSeed> ReaderAsync(bool enabled = true, bool retrying = false, DateOnly? lastBook = null)
    {
        var reader = await BooksSeed.CreateAsync(db);
        await using var context = db.NewContext();
        context.BookSettings.Add(new BookSettings
        {
            Enabled = enabled,
            DayOfWeek = 7,
            LocalTime = new TimeOnly(7, 0),
            Minimum = 5,
            NextAt = Now.AddDays(5),
            Retrying = retrying,
            LastBookDay = lastBook,
        });
        await context.SaveChangesAsync(Ct);
        return reader;
    }

    /// <summary>A book of 20 December in this state, its run started two hours after its time of 07:00.</summary>
    private async Task BookAsync(BookStatus status)
    {
        await using var context = db.NewContext();
        context.Books.Add(new Book
        {
            Status = status,
            BookDate = new DateOnly(2026, 12, 20),
            DueAt = Now.AddHours(-31),
            CreatedAt = Now.AddHours(-29),
        });
        await context.SaveChangesAsync(Ct);
    }

    private TokamaWebFactory Factory(DateTimeOffset? at = null) => new(db.ConnectionString, clockStart: at);

    /// <summary>Presses "Archive" on the card; the question the Saved page then shows, or null when it was archived at once.</summary>
    private static async Task<string?> PressAsync(HttpClient client, long save)
    {
        using var response = await SignInTestClient.PostFormAsync(
            client, "/saved?handler=archive", await client.GetStringAsync("/saved", Ct), ("saveId", $"{save}"), ("from", "1"));
        // The client follows the redirect.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var to = response.RequestMessage!.RequestUri!.PathAndQuery;
        if (to == "/saved")
        {
            return null;
        }

        Assert.Equal($"/saved?ask={save}", to);
        var page = await TodayPage.GetAsync(client, to);
        return page.Texts($"#save-{save} .saves__ask .notice__text").Single();
    }

    private async Task<bool> IsArchivedAsync(long save)
    {
        await using var context = db.NewContext();
        return (await context.Saves.FindAsync([save], Ct))!.ArchivedAt is not null;
    }

    [Fact]
    public async Task A_page_of_the_next_book_is_asked_about_and_nothing_changes_until_the_answer()
    {
        var reader = await ReaderAsync();
        var save = await reader.SaveAsync("the save");
        var other = await reader.SaveAsync("another");
        await using var factory = Factory();
        using var client = factory.CreateSignedInClient();

        Assert.Equal(_sunday, await PressAsync(client, save));

        var page = await TodayPage.GetAsync(client, $"/saved?ask={save}");
        Assert.False(await IsArchivedAsync(save));
        Assert.Equal(1, page.Count(".saves__ask[autofocus][tabindex='-1']"));
        Assert.Equal(["Archive", "Keep it"], page.Texts(".saves__ask .notice__actions .button"));
        Assert.Equal($"/saved#save-{save}", page.Document.QuerySelector(".saves__ask a")!.GetAttribute("href"));
        Assert.Equal(0, page.Count($"#save-{save} .saves__end"));
        Assert.Equal(1, page.Count($"#save-{other} .saves__end"));

        using (var confirmed = await SignInTestClient.PostFormAsync(
            client, "/saved?handler=archive", await client.GetStringAsync($"/saved?ask={save}", Ct),
            ("saveId", $"{save}"), ("from", "1"), ("confirmed", "true")))
        {
            Assert.Equal("/saved", confirmed.RequestMessage!.RequestUri!.PathAndQuery);
        }

        Assert.True(await IsArchivedAsync(save));
        Assert.Equal(["another"], (await TodayPage.GetAsync(client, "/saved/next-book")).Texts(".row__title"));
        // An old address of the question asks nothing more.
        Assert.Equal(0, (await TodayPage.GetAsync(client, $"/saved?ask={save}")).Count(".saves__ask"));

        using (await SignInTestClient.PostFormAsync(
            client, "/saved/archive?handler=moveback", await client.GetStringAsync("/saved/archive", Ct), ("saveId", $"{save}"), ("from", "1")))
        {
        }

        Assert.Equal(2, (await TodayPage.GetAsync(client, "/saved/next-book")).Count(".row__title"));
    }

    [Theory]
    [InlineData("book off")]
    [InlineData("no text")]
    [InlineData("leaves before the book")]
    [InlineData("in a book")]
    [InlineData("taken out")]
    [InlineData("book being written")]
    [InlineData("book waiting for its next try")]
    public async Task Any_other_page_is_archived_at_once(string why)
    {
        var reader = await ReaderAsync(enabled: why != "book off", retrying: why == "book waiting for its next try");
        var save = await reader.SaveAsync(
            "the save", why == "leaves before the book" ? Now.AddDays(-27) : Now.AddDays(-3), text: why != "no text");
        switch (why)
        {
            case "in a book":
                await reader.UsedAsync(BookPieceKind.Save, save);
                break;
            case "taken out":
                await reader.ExcludeAsync(BookPieceKind.Save, save);
                break;
            case "book being written":
                await BookAsync(BookStatus.Writing);
                break;
            case "book waiting for its next try":
                await BookAsync(BookStatus.Failed);
                break;
        }

        await using var factory = Factory();
        using var client = factory.CreateSignedInClient();

        Assert.Null(await PressAsync(client, save));
        Assert.True(await IsArchivedAsync(save));
    }

    [Theory]
    [InlineData(BookStatus.Writing, true)]
    // No automatic try is left, so the next book is another one.
    [InlineData(BookStatus.Failed, false)]
    public async Task A_page_that_no_book_under_way_took_is_asked_about(BookStatus status, bool savedAfter)
    {
        var reader = await ReaderAsync();
        await BookAsync(status);
        var save = await reader.SaveAsync("the save", savedAfter ? Now.AddHours(-1) : Now.AddDays(-3));
        await using var factory = Factory();
        using var client = factory.CreateSignedInClient();

        Assert.Equal(_sunday, await PressAsync(client, save));
    }

    [Theory]
    // Sunday 06:00 in Amsterdam, an hour before the book.
    [InlineData("2026-12-27T05:00Z", null, "today’s")]
    // Sunday 08:00: the next one is a week ahead.
    [InlineData("2026-12-27T07:00Z", null, "your next")]
    // Saturday 23:30 in UTC is Sunday in Amsterdam.
    [InlineData("2026-12-26T23:30Z", null, "today’s")]
    // A book of Friday leaves no room for this Sunday's.
    [InlineData("2026-12-26T12:00Z", "2026-12-25", "your next")]
    public async Task The_question_names_the_day_the_book_really_comes(string now, string? lastBook, string which)
    {
        var at = DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture);
        var reader = await ReaderAsync(
            lastBook: lastBook is null ? null : DateOnly.Parse(lastBook, System.Globalization.CultureInfo.InvariantCulture));
        var save = await reader.SaveAsync("the save", at.AddDays(-1));
        await using var factory = Factory(at);
        using var client = factory.CreateSignedInClient();

        Assert.Equal($"It won’t go into {which} book. Move it back before then and it’s in again.", await PressAsync(client, save));
    }

    [Fact]
    public async Task The_question_stands_on_the_later_page_that_has_the_card()
    {
        var reader = await ReaderAsync();
        var save = await reader.SaveAsync("the oldest", Now.AddDays(-3));
        for (var i = 0; i < 50; i++)
        {
            await reader.SaveAsync($"newer {i}", Now.AddDays(-2).AddMinutes(i));
        }

        await using var factory = Factory();
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, $"/saved?ask={save}");

        Assert.Equal(1, page.Count(".saves__item"));
        Assert.Equal($"/saved?page=2#save-{save}", page.Document.QuerySelector(".saves__ask a")!.GetAttribute("href"));
        Assert.Equal("2", page.Document.QuerySelector(".saves__ask input[name=from]")!.GetAttribute("value"));
    }

    [Theory]
    [InlineData(ColorScheme.Light)]
    [InlineData(ColorScheme.Dark)]
    public async Task On_a_phone_the_question_has_the_focus_and_works_without_a_script(ColorScheme scheme)
    {
        var reader = await ReaderAsync();
        var save = await reader.SaveAsync("the oldest", Now.AddDays(-5), "https://a-rather-long-host-name.of-a-made-up-site.example/page");
        for (var i = 0; i < 4; i++)
        {
            await reader.SaveAsync($"a newer page number {i} with a title that takes two lines on a phone", Now.AddDays(-4 + i));
        }

        await using var session = await browser.OpenWithoutScriptsAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(390, 844);
        await page.EmulateMediaAsync(new() { ColorScheme = scheme });
        await page.GotoAsync("/saved");
        var card = page.Locator($"#save-{save}");
        await card.Locator(".saves__end button").ClickAsync();

        var box = card.Locator(".saves__ask");
        await Expect(box).ToBeFocusedAsync();
        await Expect(box).ToBeInViewportAsync(new() { Ratio = 1 });
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
        await page.Keyboard.PressAsync("Escape");
        await Expect(box).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(box.Locator("button")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(box.Locator("a")).ToBeFocusedAsync();

        await page.Keyboard.PressAsync("Enter");

        await Expect(page.Locator(".saves__ask")).ToHaveCountAsync(0);
        await Expect(card.Locator(".saves__end button")).ToBeInViewportAsync();
        Assert.False(await IsArchivedAsync(save));

        await card.Locator(".saves__end button").ClickAsync();
        await box.Locator("button").ClickAsync();

        await Expect(card).ToHaveCountAsync(0);
        Assert.True(await IsArchivedAsync(save));
    }
}
