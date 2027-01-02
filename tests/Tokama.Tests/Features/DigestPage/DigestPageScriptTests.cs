using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>The page's script in a real browser: which tab is selected, and what an address brings with it.</summary>
public sealed partial class DigestPageScriptTests(TestDb db, BrowserFixture browser)
    : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    /// <summary>A digest with picks in two topics, an earlier unread pick, a read one and a list of the rest.</summary>
    private async Task<DigestPageSeed> ReaderAsync(bool picks = true, string topic = "Home", int more = 0)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        await reader.PickAsync(older, 1, "Unread");
        await reader.StateAsync(await reader.PickAsync(older, 2, "Read one"), read: true);
        var feed = await reader.FeedAsync();
        await reader.InterestsAndKeyAsync();
        var digest = await reader.DigestAsync(considered: 1, tabs: [new DigestTab("café", "Café"), new("home", topic)]);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Left out"));
        if (picks)
        {
            await reader.PickAsync(digest, 1, "A pick", p => p.Tab = "café");
        }

        for (var rank = 2; rank < 2 + more; rank++)
        {
            await reader.PickAsync(digest, rank, $"Pick {rank}");
        }

        return reader;
    }

    private static async Task AssertSelectedAsync(IPage page, string key)
    {
        await Expect(page.Locator($"#tab-{key}")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(page.Locator($"#tab-{key}")).ToHaveAttributeAsync("tabindex", "0");
        await Expect(page.Locator("[role=tab][aria-selected=true]")).ToHaveCountAsync(1);
        await Expect(page.Locator("[role=tabpanel]:visible")).ToHaveCountAsync(1);
        await Expect(page.Locator($"#panel-{key}")).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData("/today", "all")]
    [InlineData("/today#earlier", "earlier")]
    [InlineData("/today#caf%C3%A9", "café")]
    [InlineData("/today#nope", "all")]
    [InlineData("/today#%E0%A4%A", "all")]
    public async Task The_address_chooses_the_tab(string path, string key)
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);

        await session.Page.GotoAsync(path);

        await AssertSelectedAsync(session.Page, key);
    }

    /// <summary>On a phone the tabs scroll sideways, and the link stays at the end of their row.</summary>
    [Theory]
    [InlineData(390, 844)]
    [InlineData(1440, 600)]
    public async Task The_link_to_the_topics_is_in_sight(int width, int height)
    {
        var reader = await ReaderAsync(more: 8);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, height);
        await page.GotoAsync("/today");
        var link = page.GetByRole(AriaRole.Link, new() { Name = "Edit topics" });

        await Expect(link).ToBeInViewportAsync(new() { Ratio = 1 });
        Assert.Equal(width, await page.EvaluateAsync<int>("document.documentElement.scrollWidth"));
        await link.ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex("/interests$"));
    }

    [Theory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task Long_source_names_leave_the_buttons_on_the_card(int width)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync();
        for (var rank = 1; rank <= 3; rank++)
        {
            await reader.PickAsync(digest, rank, $"Pick {rank}", p => p.AlsoCovered =
            [
                new("The Renovation and Energy Efficiency Quarterly for Older Houses", "t", "https://other.example/1"),
                new(new string('m', 90), "t", "https://other.example/2"),
                new("Municipal Bulletin", "t", "https://other.example/3"),
            ]);
        }

        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, 800);
        await page.GotoAsync("/today");

        await Expect(page.Locator("#panel-all .digest-page-pick__also")).ToHaveCountAsync(3);
        Assert.Equal(width, await page.EvaluateAsync<int>("document.documentElement.scrollWidth"));
        Assert.True(await page.EvaluateAsync<bool>("""
            () => [...document.querySelectorAll('#panel-all .digest-page-pick')].every((card) => {
              const edge = card.getBoundingClientRect();
              return [...card.querySelectorAll('.digest-page-pick__foot button')].every((button) => {
                const box = button.getBoundingClientRect();
                return box.width === 0 || (box.left >= edge.left && box.right <= edge.right && box.bottom <= edge.bottom);
              });
            })
            """));

        // A press hides the names for "Saved", and the button stays under the pointer.
        var card = page.Locator("#panel-all .digest-page-pick").First;
        var thumb = card.Locator("[data-act='worth_it']");
        await thumb.ScrollIntoViewIfNeededAsync();
        var before = (await thumb.BoundingBoxAsync())!;
        await thumb.ClickAsync();
        await Expect(card.Locator("[data-feedback-saved]")).ToBeVisibleAsync();
        var after = (await thumb.BoundingBoxAsync())!;
        Assert.Equal((before.X, before.Y), (after.X, after.Y));
    }

    [Fact]
    public async Task Clicks_and_keys_move_between_tabs_and_the_address_follows()
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(390, 844); // a wide window has the lists in its side bar
        await page.GotoAsync("/today");

        await page.Locator("#tab-read").ClickAsync();
        await AssertSelectedAsync(page, "read");
        await Expect(page).ToHaveURLAsync(EndsWithRead());

        await page.EvaluateAsync("location.hash = '#not-picked'");
        await AssertSelectedAsync(page, "not-picked");

        await page.Locator("#tab-not-picked").PressAsync("Home");
        await AssertSelectedAsync(page, "all");
        await page.Keyboard.PressAsync("ArrowRight");
        await AssertSelectedAsync(page, "café");
        await Expect(page.Locator("#tab-café")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("End");
        await AssertSelectedAsync(page, "not-picked");
        await page.Keyboard.PressAsync("ArrowDown");
        await AssertSelectedAsync(page, "all");
        await page.Keyboard.PressAsync("ArrowLeft");
        await AssertSelectedAsync(page, "not-picked");
    }

    [Fact]
    public async Task On_a_wide_window_a_list_opens_from_the_side_bar_and_back_leaves_it()
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/today");
        await Expect(page.Locator("#tab-read")).ToBeHiddenAsync();

        await page.Locator("[data-list=read]").ClickAsync();

        await AssertSelectedAsync(page, "read");
        await Expect(page.Locator("[data-list][aria-current]")).ToHaveTextAsync("Read");
        await Expect(page.Locator("h1:visible")).ToHaveTextAsync("Read"); // the list is a page of its own
        await page.GoBackAsync();
        await AssertSelectedAsync(page, "all");
        await Expect(page.Locator("[data-list][aria-current]")).ToHaveCountAsync(0);

        // The keys pass over the tabs that are not there.
        await page.Locator("#tab-all").PressAsync("End");
        await AssertSelectedAsync(page, "home");
        await page.Keyboard.PressAsync("ArrowRight");
        await AssertSelectedAsync(page, "all");
    }

    /// <summary>Beside the page on a wide window, over all of it on a phone.</summary>
    [Theory]
    [InlineData(1440, false)]
    [InlineData(390, true)]
    public async Task Why_this_pick_opens_the_side_panel_and_escape_or_the_cross_closes_it(int width, bool modal)
    {
        var reader = await ReaderAsync(more: 1);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, 844);
        await page.GotoAsync("/today");
        var first = page.Locator("#panel-all article").First;
        var open = page.Locator("dialog[open]");

        var why = first.GetByRole(AriaRole.Button, new() { Name = "Why this pick: A pick" });

        await why.ClickAsync();

        await Expect(open).ToHaveCountAsync(1);
        await Expect(open.Locator("h2")).ToHaveTextAsync("A pick");
        await Expect(open.Locator("h2")).ToBeFocusedAsync();
        await Expect(first).ToHaveAttributeAsync("data-current", "");
        Assert.Equal(modal, await open.EvaluateAsync<bool>("d => d.matches(':modal')"));
        Assert.Single(page.Context.Pages); // the article itself is one step further
        await page.Keyboard.PressAsync("Escape");
        await Expect(open).ToHaveCountAsync(0);
        await Expect(why).ToBeFocusedAsync();
        await Expect(page.Locator("[data-current]")).ToHaveCountAsync(0);

        await page.Keyboard.PressAsync("Enter"); // on the button
        await open.GetByRole(AriaRole.Button, new() { Name = "Close" }).ClickAsync();
        await Expect(open).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task One_side_panel_is_open_at_a_time_and_none_beside_another_list()
    {
        var reader = await ReaderAsync(more: 1);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync("/today");
        var open = page.Locator("dialog[open]");
        await page.Locator("#panel-all article [data-panel-link]").First.ClickAsync();

        await page.Locator("#panel-all article [data-panel-link]").Last.ClickAsync();

        await Expect(open).ToHaveCountAsync(1);
        await Expect(open.Locator("h2")).ToHaveTextAsync("Pick 2");
        // The page made room: the panel covers no card.
        var card = (await page.Locator("#panel-all article").Last.BoundingBoxAsync())!;
        Assert.True(card.X + card.Width <= (await open.BoundingBoxAsync())!.X);
        await page.Locator("[data-list=earlier]").ClickAsync();
        await Expect(open).ToHaveCountAsync(0);
        await page.Locator("#panel-earlier [data-panel-link]").First.ClickAsync();
        await Expect(open.Locator("h2")).ToHaveTextAsync("Unread");
    }

    [Fact]
    public async Task Escape_leaves_the_reasons_of_a_side_panel_first()
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/today");
        await page.Locator("#panel-all article [data-panel-link]").ClickAsync();
        var panel = page.Locator("dialog[open]");
        await panel.Locator("[data-act=not_interested]").ClickAsync();
        await Expect(panel.Locator("[data-feedback-reasons]")).ToBeVisibleAsync();

        await page.Keyboard.PressAsync("Escape");

        await Expect(panel.Locator("[data-feedback-reasons]")).ToBeHiddenAsync();
        await Expect(panel).ToHaveCountAsync(1);
        await page.Keyboard.PressAsync("Escape");
        await Expect(panel).ToHaveCountAsync(0);
    }

    [Theory]
    [InlineData(1440)]
    [InlineData(390)]
    public async Task A_title_opens_the_article_and_the_rest_of_a_card_does_nothing(int width)
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.Context.RouteAsync("https://site.example/**", route => route.FulfillAsync(new() { Body = "article" }));
        await page.SetViewportSizeAsync(width, 844);
        await page.GotoAsync("/today");
        var card = page.Locator("#panel-all article");

        await card.Locator(".digest-page-pick__summary").ClickAsync();
        await card.Locator(".digest-page-pick__meta").ClickAsync();

        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);
        Assert.Single(page.Context.Pages);

        var article = await page.Context.RunAndWaitForPageAsync(() => card.Locator("h2 a").ClickAsync());

        await Expect(article).ToHaveURLAsync("https://site.example/a");
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);
        await page.BringToFrontAsync();
        await page.EvaluateAsync("location.hash = '#earlier'");
        await page.Context.RunAndWaitForPageAsync(() => page.Locator("#panel-earlier a.row__title").ClickAsync());
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Without_scripts_the_reason_stands_on_the_card()
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenWithoutScriptsAsync(db.ConnectionString);
        var page = session.Page;

        await page.GotoAsync("/today");

        var card = page.Locator("#panel-all article");
        // By class: Playwright's text search passes over everything in a noscript.
        await Expect(card.Locator(".digest-page-pick__why")).ToHaveTextAsync("A reason.");
        await Expect(card.Locator(".digest-page-pick__why")).ToBeVisibleAsync();
        await Expect(card.Locator("blockquote")).ToBeVisibleAsync();
        await Expect(card.Locator("[data-panel-link]")).ToBeHiddenAsync(); // it could open nothing
    }

    [Theory]
    [InlineData(1440, 390)]
    [InlineData(390, 1440)]
    public async Task A_window_that_crosses_the_phone_width_closes_the_side_panel(int from, int to)
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(from, 844);
        await page.GotoAsync("/today");
        await page.Locator("#panel-all article [data-panel-link]").ClickAsync();
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(1);

        await page.SetViewportSizeAsync(to, 844);

        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Closing_the_side_panel_cancels_its_open_reasons()
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/today");
        var why = page.Locator("#panel-all article [data-panel-link]");
        await why.ClickAsync();
        var panel = page.Locator("dialog[open]");
        await panel.Locator("[data-act=not_interested]").ClickAsync();
        await Expect(panel.Locator("[data-feedback-reasons]")).ToBeVisibleAsync();

        await panel.Locator("[data-panel-close]").ClickAsync();

        await Expect(why).ToBeFocusedAsync();
        await why.ClickAsync();
        await Expect(panel.Locator("[data-feedback-reasons]")).ToBeHiddenAsync();
        await Expect(panel.Locator("[data-act=not_interested]")).ToHaveAttributeAsync("aria-pressed", "false");
    }

    [Theory]
    [InlineData(1440, false, 2)]
    [InlineData(1440, true, 2)]
    [InlineData(1728, false, 3)]
    [InlineData(1728, true, 3)]
    [InlineData(390, false, 1)]
    public async Task The_cards_stand_two_in_a_row_and_three_on_a_very_wide_window(int width, bool panel, int columns)
    {
        var reader = await ReaderAsync(more: 4);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, 900);
        await page.GotoAsync("/today");
        if (panel)
        {
            await page.Locator("#panel-all article [data-panel-link]").First.ClickAsync();
        }

        Assert.Equal(columns, await page.Locator("#panel-all .digest-page__cards").EvaluateAsync<int>(
            "cards => getComputedStyle(cards).gridTemplateColumns.split(' ').length"));
    }

    /// <summary>The panel narrows the page, so what was pressed moves down: it stays in the window.</summary>
    [Theory]
    [InlineData("/today", "#panel-all article")]
    [InlineData("/today#earlier", "#panel-earlier li.row")]
    public async Task What_opened_the_side_panel_stays_in_sight(string path, string items)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        var digest = await reader.DigestAsync(considered: 1);
        for (var rank = 1; rank <= 12; rank++)
        {
            var title = $"A title long enough to need another line where the panel has taken the room, number {rank}";
            await reader.PickAsync(older, rank, "Older: " + title);
            await reader.PickAsync(digest, rank, title);
        }

        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(1280, 800);
        await page.GotoAsync(path);

        // At the top of the list nothing has to move.
        await page.Locator(items).First.Locator("[data-panel-link]").ClickAsync();
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(1);
        Assert.Equal(0, await page.EvaluateAsync<int>("window.scrollY"));
        await page.Keyboard.PressAsync("Escape");

        var item = page.Locator(items).Nth(9);
        await item.EvaluateAsync("e => e.scrollIntoView({ block: 'end', behavior: 'instant' })");
        await item.Locator("[data-panel-link]").ClickAsync();

        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(1);
        await Expect(item).ToBeInViewportAsync(new() { Ratio = 0.99f });
    }

    [Fact]
    public async Task A_digest_without_picks_opens_what_was_left_out()
    {
        var reader = await ReaderAsync(picks: false);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.GotoAsync("/today");

        await session.Page.GetByText("See what was left out").ClickAsync();

        await AssertSelectedAsync(session.Page, "not-picked");
    }

    [Fact]
    public async Task The_wait_leaves_the_address_and_stays_on_screen()
    {
        var reader = await ReaderAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;

        await page.GotoAsync("/today?wait=480#read");

        await Expect(page).ToHaveURLAsync(EndsWithRead());
        await Expect(page).Not.ToHaveURLAsync(HasQuery());
        await AssertSelectedAsync(page, "read");
        await page.EvaluateAsync("location.hash = ''");
        await Expect(page.GetByText("You can run another digest in 8 minutes.")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Run one now" })).ToBeDisabledAsync();
    }

    [Fact]
    public async Task On_a_phone_the_tab_row_scrolls_and_the_page_does_not()
    {
        // Long enough to push the Earlier tab, with its hidden "unread", past the edge of the screen.
        var reader = await ReaderAsync(topic: "Energy and heating at home");
        await using var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.SetViewportSizeAsync(390, 844);

        await session.Page.GotoAsync("/today");

        Assert.True(await session.Page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
        // A tab chosen by the address is scrolled into the row.
        await session.Page.GotoAsync("/today#not-picked");
        await Expect(session.Page.Locator("#tab-not-picked")).ToBeInViewportAsync(new() { Ratio = 1 });
    }

    [Fact]
    public async Task A_tab_chosen_far_down_a_list_opens_at_its_top()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(considered: 30);
        for (var i = 1; i <= 30; i++)
        {
            await reader.SentAsync(digest, await reader.ItemAsync(feed, $"Left out {i}"));
        }

        for (var rank = 1; rank <= 9; rank++)
        {
            await reader.PickAsync(digest, rank, $"Pick {rank}");
        }

        await using var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.GotoAsync("/today");
        await session.Page.Locator("#panel-all article").Last.ScrollIntoViewIfNeededAsync();

        await session.Page.Locator("[data-list=not-picked]").ClickAsync();

        await Expect(session.Page.Locator("#panel-not-picked .digest-page__panel-note")).ToBeInViewportAsync();
    }

    [Theory]
    [InlineData(-360, "Ranking your feeds now")]
    [InlineData(-1, "You can run another digest in 9 minutes.")]
    public async Task Run_one_now_posts_and_comes_back_to_today(int lastRunMinutes, string shown)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync(started: DigestPageSeed.Now.AddMinutes(lastRunMinutes));
        await reader.PickAsync(digest, 1, "A pick");
        await reader.ReadyAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.GotoAsync("/today");
        session.Clock.Advance(TimeSpan.FromSeconds(1)); // a press sooner than this counts as a double tap

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Run one now" }).ClickAsync();

        await Expect(session.Page.GetByText(shown)).ToBeVisibleAsync();
        await Expect(session.Page).ToHaveURLAsync(EndsWithToday());
    }

    [GeneratedRegex("/today$")]
    private static partial Regex EndsWithToday();

    [GeneratedRegex("/today#read$")]
    private static partial Regex EndsWithRead();

    [GeneratedRegex(@"\?")]
    private static partial Regex HasQuery();
}
