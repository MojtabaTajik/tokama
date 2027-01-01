using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Books;

/// <summary>What the box after a press says while the weekly book is on, in a real browser.</summary>
public sealed class BookScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    [Fact]
    public async Task Worth_it_says_in_your_next_book_and_a_reason_says_saved()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(considered: 1);
        var item = await reader.ItemAsync(feed, "A pick");
        await reader.SentAsync(digest, item);
        var pick = await reader.PickAsync(digest, 1, "A pick", p => p.ItemId = item);
        await reader.SqlAsync(
            $"INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum) VALUES (1, true, 7, '07:00', 5)");

        await using var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.GotoAsync("/today");
        var card = session.Page.Locator($"#panel-all [data-pick-id='{pick}']");
        var box = card.Locator("[data-feedback-saved]");

        await card.Locator("[data-act='worth_it']").ClickAsync();
        await Expect(box).ToContainTextAsync("In your next book", new() { UseInnerText = true });
        await Expect(box).Not.ToContainTextAsync("Saved", new() { UseInnerText = true });

        await card.Locator("[data-act='not_interested']").ClickAsync();
        await card.Locator("[data-reason='shallow']").ClickAsync();
        await Expect(box).ToContainTextAsync("Saved", new() { UseInnerText = true });
        await Expect(box).Not.ToContainTextAsync("In your next book", new() { UseInnerText = true });
    }

    /// <summary>Two cards in a row are narrow: what a press says wraps there, and nothing leaves the card.</summary>
    [Theory]
    [InlineData(1366, true)]
    [InlineData(880, false)]
    [InlineData(720, false)]
    [InlineData(390, false)]
    [InlineData(320, false)]
    public async Task In_your_next_book_leaves_the_icons_on_a_narrow_card(int width, bool panel)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(considered: 3);
        await reader.PickAsync(digest, 1, "First");
        var item = await reader.ItemAsync(feed, "Second");
        await reader.SentAsync(digest, item);
        var pick = await reader.PickAsync(digest, 2, "Second", p => p.ItemId = item);
        await reader.PickAsync(digest, 3, "Third");
        await reader.SqlAsync(
            $"INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum) VALUES (1, true, 7, '07:00', 5)");
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, 800);
        await page.GotoAsync("/today");
        if (panel)
        {
            await page.Locator("#panel-all article [data-panel-link]").First.ClickAsync();
        }

        var card = page.Locator($"#panel-all [data-pick-id='{pick}']");
        var last = card.Locator("[data-act='mark_read']");
        // The foot can take two lines here: the card grows, and the reasons start below the buttons.
        await card.Locator("[data-act='not_interested']").ClickAsync();
        var buttons = (await card.Locator(".digest-page-pick__actions").BoundingBoxAsync())!;
        var reasons = (await card.Locator("[data-feedback-reasons]").BoundingBoxAsync())!;
        Assert.True(reasons.Y >= buttons.Y + buttons.Height, $"the reasons start at {reasons.Y}, over the buttons");
        await card.Locator("[data-act='cancel']").ClickAsync();

        var before = (await last.BoundingBoxAsync())!;
        var source = (await card.Locator(".digest-page-pick__meta").BoundingBoxAsync())!;
        Assert.True(source.Width >= 160, $"the source is squeezed to {source.Width}"); // else the buttons take a new line

        await card.Locator("[data-act='worth_it']").ClickAsync();

        // Seen, and not only in the page: the box shows when the server has the press.
        await Expect(card.Locator("[data-feedback-saved]")).ToBeVisibleAsync();
        await Expect(card.Locator("[data-feedback-saved]")).ToContainTextAsync("In your next book", new() { UseInnerText = true });
        // Not pushed to the side, over the edge of the card: the text takes more lines instead.
        var after = (await last.BoundingBoxAsync())!;
        var edge = (await card.BoundingBoxAsync())!;
        Assert.Equal(before.X, after.X);
        Assert.True(after.X + after.Width <= edge.X + edge.Width, $"{after.X + after.Width} passes {edge.X + edge.Width}");
    }
}
