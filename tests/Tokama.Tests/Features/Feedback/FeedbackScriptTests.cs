using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Feedback;

/// <summary><c>feedback.js</c> in a real browser: what the reader sees, and what reaches the database.</summary>
public sealed class FeedbackScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    /// <summary>Notes every request the script makes: its body, its keepalive flag and whether it has its answer.</summary>
    private const string _recordFetch = """
        window.sent = [];
        const real = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const entry = { body: JSON.parse(options.body), keepalive: options.keepalive === true, done: false };
          window.sent.push(entry);
          return real(url, options).finally(() => { entry.done = true; });
        };
        """;

    private static readonly DateTime _start = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A reader on <c>/today</c> with one pick (in All and in its topic), an earlier one and an article left out.</summary>
    private sealed record Screen(BrowserSession Session, DigestPageSeed Reader, long Pick, long Earlier) : IAsyncDisposable
    {
        public IPage Page => Session.Page;

        public ILocator Card => Page.Locator($"#panel-all [data-pick-id='{Pick}']");

        public ILocator Copy => Page.Locator($"#panel-home [data-pick-id='{Pick}']");

        public ILocator Row => Page.Locator($"#panel-earlier [data-pick-id='{Earlier}']");

        /// <summary>The side panel of the pick: one more copy of it.</summary>
        public ILocator Detail => Page.Locator($"dialog[data-pick-id='{Pick}']");

        public ILocator Missed => Page.Locator("#panel-not-picked [data-item-id]");

        public static ILocator Button(ILocator card, string act) => card.Locator($"[data-act={act}]");

        /// <summary>Goes to a list from the side bar, or back to the picks.</summary>
        public Task ShowAsync(string tab) => tab == "all"
            ? Page.EvaluateAsync("location.hash = ''")
            : Page.Locator($"[data-list={tab}]").ClickAsync();

        public Task PressAsync(string act) => Button(Card, act).ClickAsync();

        public Task ReasonAsync(string reason) => Card.Locator($"[data-reason={reason}]").ClickAsync();

        public Task<int> SentAsync() => Page.EvaluateAsync<int>("window.sent.length");

        /// <summary>Waits until that many requests have their answer (or have failed), and no more were made.</summary>
        public async Task AnsweredAsync(int count)
        {
            await Page.WaitForFunctionAsync("n => window.sent.filter(x => x.done).length >= n", count);
            Assert.Equal(count, await SentAsync());
        }

        /// <summary>Stops the page's clock, so a timer runs only when the test says so.</summary>
        public async Task PauseAsync() => await Page.Clock.PauseAtAsync(_start.AddMinutes(1));

        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    private async Task<Screen> OpenAsync(bool clock = false)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        var earlier = await reader.PickAsync(older, 1, "Earlier one");
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(considered: 1);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Left out"));
        var pick = await reader.PickAsync(digest, 1, "A pick", p => p.AlsoCovered = [new("Also", "t", "https://site.example/also")]);

        var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.Context.RouteAsync("https://site.example/**", route => route.FulfillAsync(new() { Body = "article" }));
        await session.Page.AddInitScriptAsync(_recordFetch);
        if (clock)
        {
            await session.Page.Clock.InstallAsync(new() { TimeDate = _start });
        }

        await session.Page.GotoAsync("/today");
        return new Screen(session, reader, pick, earlier);
    }

    private async Task<List<(FeedbackAction Action, RatingReason? Reason)>> EventsAsync(Screen screen)
    {
        await using var context = db.NewContext();
        var events = await context.FeedbackEvents.OrderBy(e => e.Id).ToListAsync(Ct);
        return [.. events.Select(e => (e.Action, e.Reason))];
    }

    private async Task<PickRating?> RatingAsync(long pick)
    {
        await using var context = db.NewContext();
        return (await context.PickStates.SingleOrDefaultAsync(s => s.PickId == pick, Ct))?.Rating;
    }

    private static Task PressedAsync(ILocator card, string act, bool pressed = true) =>
        Expect(Screen.Button(card, act)).ToHaveAttributeAsync("aria-pressed", pressed ? "true" : "false");

    private static async Task HideAsync(IPage page) => await page.EvaluateAsync(
        "() => { Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' });" +
        " document.dispatchEvent(new Event('visibilitychange')); }");

    private static async Task LeaveAsync(IPage page) => await page.EvaluateAsync("window.dispatchEvent(new Event('pagehide'))");

    [Fact]
    public async Task Rapid_presses_send_the_final_rating_only()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();

        await screen.PressAsync("worth_it");
        await screen.PressAsync("not_interested");
        await Expect(screen.Card.Locator("[data-feedback-reasons]")).ToBeVisibleAsync();
        await PressedAsync(screen.Card, "worth_it", false);
        await screen.ReasonAsync("shallow");

        await Expect(Screen.Button(screen.Card, "not_interested")).ToHaveTextAsync("Not interested · Shallow", new() { UseInnerText = true });
        await Expect(Screen.Button(screen.Card, "not_interested")).ToBeFocusedAsync();
        await PressedAsync(screen.Copy, "not_interested");
        await Expect(screen.Card.Locator("[data-feedback-saved]")).ToBeHiddenAsync(); // nothing is saved yet
        await PressedAsync(screen.Card, "mark_read", false);
        await screen.Page.Clock.RunForAsync(900);
        Assert.Equal(0, await screen.SentAsync()); // the settle time: more presses can still follow
        await screen.Page.Clock.RunForAsync(100);

        await Expect(screen.Card.Locator("[data-feedback-saved]")).ToBeVisibleAsync();
        await screen.AnsweredAsync(1);
        Assert.Equal([(FeedbackAction.NotInterested, (RatingReason?)RatingReason.Shallow)], await EventsAsync(screen));
    }

    [Fact]
    public async Task On_a_phone_a_chosen_reason_keeps_the_three_buttons_on_one_line()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.Page.SetViewportSizeAsync(390, 844);
        await screen.PauseAsync();
        var disliked = Screen.Button(screen.Card, "not_interested");

        async Task AssertOneLineAsync()
        {
            var tops = new List<float>();
            foreach (var act in new[] { "worth_it", "not_interested", "mark_read" })
            {
                tops.Add((await Screen.Button(screen.Card, act).BoundingBoxAsync())!.Y);
            }

            Assert.Single(tops.Distinct());
        }

        await screen.PressAsync("not_interested");
        await screen.ReasonAsync("already-knew");
        await AssertOneLineAsync(); // with "Mark read", before the answer
        await screen.Page.Clock.RunForAsync(1000);
        await PressedAsync(screen.Card, "mark_read");
        await AssertOneLineAsync();
        // Hidden from sight only: the button keeps its whole name.
        await Expect(disliked).ToHaveTextAsync("Not interested · Already knew", new() { UseInnerText = true });
    }

    [Fact]
    public async Task Undo_is_offered_for_ten_seconds_and_keeps_the_article_read()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        var saved = screen.Card.Locator("[data-feedback-saved]");

        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);
        await Expect(saved).ToBeVisibleAsync();
        await PressedAsync(screen.Card, "mark_read"); // the server stores "read" with a rating
        await PressedAsync(screen.Copy, "mark_read");
        await screen.PressAsync("not_interested"); // Undo is still there while the reasons are open, and closes them
        await screen.PressAsync("undo");

        await Expect(screen.Card.Locator("[data-feedback-reasons]")).ToBeHiddenAsync();
        await PressedAsync(screen.Card, "not_interested", false);
        await PressedAsync(screen.Card, "worth_it", false);
        await PressedAsync(screen.Card, "mark_read");
        await Expect(saved).ToBeHiddenAsync();
        await Expect(Screen.Button(screen.Card, "worth_it")).ToBeFocusedAsync();
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(2);
        Assert.Null(await RatingAsync(screen.Pick));

        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);
        await Expect(saved).ToBeVisibleAsync();
        await screen.Page.Clock.RunForAsync(9900);
        await Expect(saved).ToBeVisibleAsync();
        await screen.Page.Clock.RunForAsync(200);
        await Expect(saved).ToBeHiddenAsync();

        await screen.PressAsync("worth_it"); // the pressed rating again clears it
        await PressedAsync(screen.Card, "worth_it", false);
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(4);
        Assert.Null(await RatingAsync(screen.Pick));
    }

    [Theory]
    [InlineData(0)] // no network
    [InlineData(429)]
    [InlineData(503)]
    public async Task A_request_that_fails_is_sent_again_three_times_and_then_given_up(int status)
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.Page.RouteAsync("**/api/feedback", route => status == 0 ? route.AbortAsync() : route.FulfillAsync(new() { Status = status }));
        await screen.PauseAsync();
        var error = screen.Card.Locator("[data-feedback-error]");

        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1);
        var tries = 1;
        foreach (var wait in new[] { 2000, 4000, 8000 })
        {
            await screen.Page.Clock.RunForAsync(wait - 100);
            Assert.Equal(tries, await screen.SentAsync());
            await PressedAsync(screen.Card, "worth_it");
            await Expect(error).ToBeHiddenAsync();
            await screen.Page.Clock.RunForAsync(100);
            await screen.AnsweredAsync(++tries);
        }

        await Expect(error).ToBeVisibleAsync();
        await PressedAsync(screen.Card, "worth_it", false);
        await PressedAsync(screen.Card, "mark_read", false); // nothing was stored, so nothing says "Read"
        await Expect(screen.Card.Locator("[data-feedback-saved]")).ToBeHiddenAsync();
        await screen.Page.Clock.RunForAsync(60_000);
        Assert.Equal(4, await screen.SentAsync());
        Assert.Empty(await EventsAsync(screen));

        await screen.Page.ReloadAsync();
        await screen.Page.Clock.RunForAsync(5000);
        await PressedAsync(screen.Card, "worth_it", false);
        Assert.Equal(0, await screen.SentAsync());
    }

    [Fact]
    public async Task A_press_after_the_notice_is_sent_again()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.Page.RouteAsync("**/api/feedback", route => route.AbortAsync());
        await screen.PauseAsync();
        await screen.PressAsync("worth_it");
        var tries = 0;
        foreach (var wait in new[] { 1000, 2000, 4000, 8000 })
        {
            await screen.Page.Clock.RunForAsync(wait);
            await screen.AnsweredAsync(++tries);
        }

        await Expect(screen.Card.Locator("[data-feedback-error]")).ToBeVisibleAsync();
        await screen.Page.UnrouteAsync("**/api/feedback");

        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);

        await Expect(screen.Card.Locator("[data-feedback-saved]")).ToBeVisibleAsync();
        Assert.Equal([(FeedbackAction.WorthIt, (RatingReason?)null)], await EventsAsync(screen));
    }

    [Fact]
    public async Task A_right_click_on_a_title_does_not_mark_the_article_read()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();

        await screen.Card.Locator("h2 a").ClickAsync(new() { Button = MouseButton.Right });
        await screen.Page.Clock.RunForAsync(5000);

        Assert.Equal(0, await screen.SentAsync());
    }

    [Fact]
    public async Task A_refusal_puts_the_button_back_at_once_and_shows_the_notice_until_the_next_press()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.Page.RouteAsync("**/api/feedback", route => route.FulfillAsync(new() { Status = 400 }));
        await screen.PauseAsync();

        foreach (var (tab, card) in new[] { ("all", screen.Card), ("earlier", screen.Row) })
        {
            await screen.ShowAsync(tab);
            await Screen.Button(card, "worth_it").ClickAsync();
            await screen.Page.Clock.RunForAsync(1000);
            await Expect(card.Locator("[data-feedback-error]"))
                .ToHaveTextAsync("Couldn’t save that. Try again.", new() { UseInnerText = true });
            await PressedAsync(card, "worth_it", false);
            await PressedAsync(card, "mark_read", false);
        }

        await screen.Page.Clock.RunForAsync(60_000);
        Assert.Equal(2, await screen.SentAsync());
        await Screen.Button(screen.Row, "not_interested").ClickAsync(); // opens the reasons, sends nothing
        await Expect(screen.Row.Locator("[data-feedback-error]")).ToBeHiddenAsync();

        await screen.ShowAsync("not-picked");
        await Screen.Button(screen.Missed, "should_have_picked").ClickAsync();
        await screen.Page.Clock.RunForAsync(1000);
        await Expect(screen.Missed.Locator("[data-feedback-error]")).ToBeVisibleAsync();
        await PressedAsync(screen.Missed, "should_have_picked", false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaving_the_page_sends_what_waits_at_once_with_keepalive(bool hidden)
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        await screen.PressAsync("mark_read");
        Assert.Equal(0, await screen.SentAsync());

        await (hidden ? HideAsync(screen.Page) : LeaveAsync(screen.Page));

        await screen.AnsweredAsync(1);
        Assert.True(await screen.Page.EvaluateAsync<bool>("window.sent[0].keepalive"));
        Assert.Equal([(FeedbackAction.MarkRead, (RatingReason?)null)], await EventsAsync(screen));
    }

    [Fact]
    public async Task Coming_back_online_sends_what_waits_without_waiting_for_the_next_try()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.Page.RouteAsync("**/api/feedback", route => route.AbortAsync());
        await screen.PauseAsync();
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1);
        await screen.Page.UnrouteAsync("**/api/feedback");

        await screen.Page.EvaluateAsync("window.dispatchEvent(new Event('online'))");

        await screen.AnsweredAsync(2);
        await PressedAsync(screen.Card, "mark_read");
        Assert.Single(await EventsAsync(screen));
    }

    [Fact]
    public async Task One_request_at_a_time_and_the_newest_press_wins()
    {
        await using var screen = await OpenAsync(clock: true);
        var release = new TaskCompletionSource();
        await screen.Page.RouteAsync("**/api/feedback", async route =>
        {
            await release.Task;
            await route.ContinueAsync();
        });
        await screen.PauseAsync();

        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.PressAsync("not_interested");
        await screen.ReasonAsync("duplicate");
        await LeaveAsync(screen.Page);
        await screen.Page.Clock.RunForAsync(5000);
        Assert.Equal(1, await screen.SentAsync());
        release.SetResult();

        await screen.AnsweredAsync(2);
        await Expect(screen.Card.Locator("[data-feedback-saved]")).ToBeVisibleAsync();
        Assert.Equal(
            [(FeedbackAction.WorthIt, null), (FeedbackAction.NotInterested, (RatingReason?)RatingReason.Duplicate)],
            await EventsAsync(screen));
    }

    [Fact]
    public async Task The_reasons_can_be_left_without_losing_the_rating()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        var reasons = screen.Card.Locator("[data-feedback-reasons]");
        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1);

        await screen.PressAsync("not_interested");
        await screen.PressAsync("cancel");
        await Expect(reasons).ToBeHiddenAsync();
        await PressedAsync(screen.Card, "worth_it");
        await Expect(Screen.Button(screen.Card, "not_interested")).ToBeFocusedAsync();
        await screen.PressAsync("not_interested");
        await screen.PressAsync("worth_it");
        await Expect(reasons).ToBeHiddenAsync();
        await PressedAsync(screen.Card, "worth_it");

        await screen.Page.Clock.RunForAsync(5000);
        Assert.Equal(1, await screen.SentAsync());
        Assert.Equal(PickRating.WorthIt, await RatingAsync(screen.Pick));
    }

    [Fact]
    public async Task A_hint_says_what_a_press_does_on_every_copy_and_is_not_part_of_the_name()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        var up = Screen.Button(screen.Card, "worth_it");
        var down = Screen.Button(screen.Card, "not_interested");
        var read = Screen.Button(screen.Card, "mark_read");
        async Task HintsAsync(ILocator card, string worth, string not, string check)
        {
            await Expect(Screen.Button(card, "worth_it")).ToHaveAttributeAsync("data-hint", worth);
            await Expect(Screen.Button(card, "not_interested")).ToHaveAttributeAsync("data-hint", not);
            await Expect(Screen.Button(card, "mark_read")).ToHaveAttributeAsync("data-hint", check);
        }

        await HintsAsync(screen.Card, "Worth it", "Not interested", ""); // the words "Mark read" are on the button
        await Expect(read).ToHaveTextAsync("Mark read", new() { UseInnerText = true });
        await Expect(screen.Card.Locator("[title]")).ToHaveCountAsync(0);

        await screen.PressAsync("worth_it");
        await HintsAsync(screen.Card, "Undo “Worth it”", "Not interested", "");
        await up.HoverAsync();
        await Expect(up).ToHaveAccessibleNameAsync("Worth it"); // the hint is drawn, and is no second name
        await screen.PressAsync("worth_it");
        await HintsAsync(screen.Card, "Worth it", "Not interested", "");

        await screen.PressAsync("not_interested");
        await Expect(down).ToHaveAttributeAsync("data-hint", ""); // it looks pressed, and a press only closes
        await screen.ReasonAsync("shallow");
        await HintsAsync(screen.Card, "Worth it", "Undo “Not interested · Shallow”", "");
        await HintsAsync(screen.Copy, "Worth it", "Undo “Not interested · Shallow”", "");
        await Expect(down).ToHaveAccessibleNameAsync("Not interested · Shallow");

        await screen.PressAsync("mark_read");
        await Expect(read).ToHaveTextAsync("Read", new() { UseInnerText = true });
        await Expect(read).ToHaveAccessibleNameAsync("Read");
        foreach (var button in new[] { down, read }) // both pressed: the accent of the light theme
        {
            await Expect(button).ToHaveCSSAsync("color", "rgb(26, 79, 224)");
        }
        await HintsAsync(screen.Copy, "Worth it", "Undo “Not interested · Shallow”", "Mark as unread");

        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(2);
        await screen.Page.ReloadAsync();
        await HintsAsync(screen.Card, "Worth it", "Undo “Not interested · Shallow”", "Mark as unread"); // as the server renders
    }

    [Fact]
    public async Task A_failed_save_puts_the_hint_back()
    {
        await using var screen = await OpenAsync();
        await screen.Page.RouteAsync("**/api/feedback", r => r.FulfillAsync(new() { Status = 400 }));

        await screen.PressAsync("worth_it");

        await Expect(screen.Card.Locator("[data-feedback-error]")).ToBeVisibleAsync();
        await Expect(Screen.Button(screen.Card, "worth_it")).ToHaveAttributeAsync("data-hint", "Worth it");
        await Expect(Screen.Button(screen.Copy, "worth_it")).ToHaveAttributeAsync("data-hint", "Worth it");
    }

    [Fact]
    public async Task The_keyboard_shows_a_hint_and_Escape_hides_it_and_still_cancels_the_reasons()
    {
        await using var screen = await OpenAsync();
        var up = Screen.Button(screen.Card, "worth_it");
        var down = Screen.Button(screen.Card, "not_interested");
        await screen.Card.Locator("[data-panel-link]").FocusAsync();

        await screen.Page.Keyboard.PressAsync("Tab");
        await Expect(up).ToBeFocusedAsync();
        await HintIsAsync(up, "1");
        await screen.Page.Keyboard.PressAsync("Escape");
        await HintIsAsync(up, "none");
        await screen.Page.Keyboard.PressAsync("Tab");
        await screen.Page.Keyboard.PressAsync("Shift+Tab");
        await HintIsAsync(up, "1"); // back again, it says it again

        await screen.Page.Keyboard.PressAsync("Tab");
        await screen.Page.Keyboard.PressAsync("Enter");
        await Expect(screen.Card.Locator("[data-feedback-reasons]")).ToBeVisibleAsync();
        await Expect(down).ToBeFocusedAsync();
        await screen.Page.Keyboard.PressAsync("Escape");
        await Expect(screen.Card.Locator("[data-feedback-reasons]")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task A_hint_closed_with_Escape_stays_closed_when_the_pointer_leaves_the_focused_button()
    {
        await using var screen = await OpenAsync();
        var up = Screen.Button(screen.Card, "worth_it");
        await screen.Card.Locator("[data-panel-link]").FocusAsync();
        await screen.Page.Keyboard.PressAsync("Tab");
        await up.HoverAsync();

        await screen.Page.Keyboard.PressAsync("Escape");
        await screen.Page.Mouse.MoveAsync(0, 0);

        await HintIsAsync(up, "none");
        await up.HoverAsync(); // the pointer comes anew
        await HintIsAsync(up, "1");
    }

    [Fact]
    public async Task A_click_that_moves_the_focus_to_a_thumb_opens_no_hint_until_the_pointer_comes()
    {
        await using var screen = await OpenAsync();
        var up = Screen.Button(screen.Card, "worth_it");
        var down = Screen.Button(screen.Card, "not_interested");

        await screen.PressAsync("not_interested");
        await screen.ReasonAsync("shallow");
        await screen.Page.Mouse.MoveAsync(0, 0);
        await Expect(down).ToBeFocusedAsync();
        await HintIsAsync(down, "none");
        await down.HoverAsync();
        await HintIsAsync(down, "1");

        await screen.PressAsync("undo");
        await screen.Page.Mouse.MoveAsync(0, 0);
        await Expect(up).ToBeFocusedAsync();
        await HintIsAsync(up, "none");
    }

    /// <summary>The hint is a pseudo-element: waits until it is not drawn ("none") or has this opacity.</summary>
    private static async Task HintIsAsync(ILocator button, string expected) => await button.Page.WaitForFunctionAsync(
        "([b, v]) => { const s = getComputedStyle(b, '::after'); return (s.display === 'none' || s.content === 'none' ? 'none' : s.opacity) === v; }",
        new object[] { await button.ElementHandleAsync(), expected });

    [Theory]
    [InlineData(1280)]
    [InlineData(390)]
    [InlineData(320)]
    public async Task The_longest_hint_stays_inside_the_window(int width)
    {
        await using var screen = await OpenAsync();
        await screen.Page.SetViewportSizeAsync(width, 844);
        await screen.PressAsync("not_interested");
        await screen.ReasonAsync("already-knew");

        foreach (var (tab, card) in new[] { ("all", screen.Card), ("earlier", screen.Row) })
        {
            if (tab == "earlier")
            {
                await screen.Page.EvaluateAsync("location.hash = 'earlier'");
                await Screen.Button(card, "not_interested").ClickAsync();
                await card.Locator("[data-reason=already-knew]").ClickAsync();
            }

            var button = Screen.Button(card, "not_interested");
            await screen.Page.Mouse.MoveAsync(0, 0);
            await button.HoverAsync(); // the click on the reason left the hint closed until the pointer comes
            var left = await button.EvaluateAsync<double>(
                "b => b.getBoundingClientRect().right - parseFloat(getComputedStyle(b, '::after').width)"); // border-box
            Assert.True(left >= 0, $"{tab} at {width}: the hint starts at {left}");

            // At the window's top edge it opens downwards.
            await button.EvaluateAsync("b => { document.body.style.paddingBottom = '100vh'; scrollBy(0, b.getBoundingClientRect().top - 8); }");
            await screen.Page.Mouse.MoveAsync(0, 0);
            await button.HoverAsync();
            await Expect(button).ToHaveAttributeAsync("data-hint-below", "");
            await button.EvaluateAsync("b => scrollBy(0, b.getBoundingClientRect().top - 300)");
            await screen.Page.Mouse.MoveAsync(0, 0);
            await button.HoverAsync();
            await Expect(button).Not.ToHaveAttributeAsync("data-hint-below", "");

            // The keyboard gets there too.
            await screen.Page.Mouse.MoveAsync(0, 0);
            await button.BlurAsync();
            await button.EvaluateAsync("b => scrollBy(0, b.getBoundingClientRect().top - 8)");
            await button.FocusAsync();
            await Expect(button).ToHaveAttributeAsync("data-hint-below", "");
        }
    }

    [Fact]
    public async Task A_read_pick_is_dashed_and_plain_and_keeps_its_ring_while_its_panel_is_open()
    {
        await using var screen = await OpenAsync();
        var title = screen.Card.Locator("h2");
        await screen.PressAsync("mark_read");

        await Expect(screen.Card).ToHaveCSSAsync("border-top-style", "dashed");
        await Expect(screen.Card).ToHaveCSSAsync("box-shadow", "none");
        await Expect(title).ToHaveCSSAsync("font-weight", "400");

        await screen.Card.Locator("[data-panel-link]").ClickAsync();
        await Expect(screen.Card).ToHaveCSSAsync("border-top-style", "solid");
        await Expect(screen.Card).Not.ToHaveCSSAsync("box-shadow", "none");

        await screen.Detail.Locator("[data-panel-close]").ClickAsync();
        await screen.ShowAsync("earlier");
        var rowTitle = screen.Row.Locator(".row__title");
        await Screen.Button(screen.Row, "mark_read").ClickAsync();
        await Expect(rowTitle).ToHaveCSSAsync("font-weight", "400");
        await Screen.Button(screen.Row, "mark_read").ClickAsync();
        await Expect(rowTitle).ToHaveCSSAsync("font-weight", "500");
    }

    [Fact]
    public async Task On_a_phone_the_three_buttons_of_the_panel_share_one_line()
    {
        await using var screen = await OpenAsync();
        await screen.Page.SetViewportSizeAsync(390, 844);
        await screen.Card.Locator("[data-panel-link]").ClickAsync();
        var tops = new List<float>();
        foreach (var act in new[] { "worth_it", "not_interested", "mark_read" })
        {
            tops.Add((await Screen.Button(screen.Detail, act).BoundingBoxAsync())!.Y);
        }

        Assert.Single(tops.Distinct());
    }

    [Fact]
    public async Task Opening_the_article_marks_it_read_and_the_other_links_do_not()
    {
        await using var screen = await OpenAsync();

        await screen.Card.Locator("[data-panel-link]").ClickAsync();
        await screen.Detail.Locator("dd a").ClickAsync(new() { Button = MouseButton.Middle });
        await PressedAsync(screen.Card, "mark_read", false);
        await screen.Detail.Locator("[data-panel-close]").ClickAsync();
        await screen.Card.Locator("h2 a").ClickAsync(); // the title is the article
        await PressedAsync(screen.Card, "mark_read");
        await PressedAsync(screen.Copy, "mark_read");
        await screen.Card.Locator("h2 a").ClickAsync(new() { Button = MouseButton.Middle }); // read already: nothing to tell
        await screen.ShowAsync("earlier");
        await screen.Row.Locator("[data-panel-link]").ClickAsync();
        await Expect(Screen.Button(screen.Row, "mark_read")).ToHaveAttributeAsync("aria-pressed", "false");
        await screen.Page.Locator("dialog[open]").GetByRole(AriaRole.Link, new() { Name = "Open article" }).ClickAsync();

        await PressedAsync(screen.Row, "mark_read");
        await Expect(Screen.Button(screen.Row, "mark_read")).ToHaveTextAsync("Read", new() { UseInnerText = true });
        await screen.AnsweredAsync(2);
        Assert.Equal([(FeedbackAction.Click, null), (FeedbackAction.Click, (RatingReason?)null)], await EventsAsync(screen));
    }

    [Fact]
    public async Task Escape_closes_the_reasons_as_Cancel_does_and_only_from_there()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        var reasons = screen.Card.Locator("[data-feedback-reasons]");
        var opener = Screen.Button(screen.Card, "not_interested");

        await screen.PressAsync("not_interested");
        await Screen.Button(screen.Card, "worth_it").FocusAsync();
        await screen.Page.Keyboard.PressAsync("Escape");
        await Expect(reasons).ToBeVisibleAsync(); // the reader is somewhere else
        await screen.ShowAsync("earlier");
        await Screen.Button(screen.Row, "not_interested").FocusAsync();
        await screen.Page.Keyboard.PressAsync("Escape"); // at the button of another pick
        await screen.ShowAsync("all");
        await Expect(reasons).ToBeVisibleAsync();

        foreach (var from in new[] { opener, screen.Card.Locator("[data-reason=shallow]"), Screen.Button(screen.Card, "cancel") })
        {
            if (!await reasons.IsVisibleAsync())
            {
                await screen.PressAsync("not_interested");
            }

            await from.FocusAsync();
            await screen.Page.Keyboard.PressAsync("Escape");

            await Expect(reasons).ToBeHiddenAsync();
            await Expect(opener).ToBeFocusedAsync();
            await Expect(opener).ToHaveAttributeAsync("aria-pressed", "false");
        }

        await screen.Page.Clock.RunForAsync(1000);
        Assert.Equal(0, await screen.SentAsync());
    }

    [Theory]
    [InlineData("all", "worth_it", FeedbackAction.WorthIt)]
    [InlineData("not-picked", "should_have_picked", FeedbackAction.ShouldHavePicked)]
    public async Task A_double_click_is_one_press(string tab, string act, FeedbackAction stored)
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        await screen.ShowAsync(tab);
        var card = tab == "all" ? screen.Card : screen.Missed;

        await Screen.Button(card, act).DblClickAsync();
        await screen.Page.Clock.RunForAsync(1000);

        await screen.AnsweredAsync(1);
        await PressedAsync(card, act);
        Assert.Equal([(stored, (RatingReason?)null)], await EventsAsync(screen));
        await using var context = db.NewContext();
        Assert.Equal(
            stored == FeedbackAction.ShouldHavePicked ? 1 : 0,
            await context.MissedPicks.CountAsync(Ct));
    }

    [Fact]
    public async Task Two_single_clicks_still_clear_a_rating()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();

        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1100);
        await screen.AnsweredAsync(1);
        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1100);
        await screen.AnsweredAsync(2);

        await PressedAsync(screen.Card, "worth_it", false);
        Assert.Null(await RatingAsync(screen.Pick));
    }

    [Theory]
    [InlineData("all", "worth_it")]
    [InlineData("earlier", "worth_it")]
    [InlineData("not-picked", "should_have_picked")]
    public async Task An_ended_session_is_said_with_a_way_back_in(string tab, string act)
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.Page.RouteAsync("**/api/feedback", route => route.FulfillAsync(new() { Status = 401 }));
        await screen.PauseAsync();
        await screen.ShowAsync(tab);
        var card = tab == "all" ? screen.Card : tab == "earlier" ? screen.Row : screen.Missed;
        var notice = card.Locator("[data-feedback-error]");

        await Screen.Button(card, act).ClickAsync();
        await screen.Page.Clock.RunForAsync(1000);

        await Expect(notice).ToHaveTextAsync("You’re signed out, so that wasn’t saved. Sign in again", new() { UseInnerText = true });
        await Expect(notice.GetByRole(AriaRole.Link, new() { Name = "Sign in again" }))
            .ToHaveAttributeAsync("href", "/signin?returnUrl=%2Ftoday");
        // Spaces that do not break: a narrow screen moves the link as a whole.
        Assert.Equal("Sign\u00a0in\u00a0again", await notice.Locator("a").TextContentAsync());
        await PressedAsync(card, act, false);

        // Signed in again in another tab: the next press is saved and the notice goes.
        await screen.Page.UnrouteAsync("**/api/feedback");
        await Screen.Button(card, act).ClickAsync();
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(2);

        await Expect(notice).ToBeHiddenAsync();
        await PressedAsync(card, act);
        await Expect(card.Locator("[data-feedback-saved]")).ToHaveCountAsync(act == "worth_it" ? 1 : 0);
        if (act == "worth_it")
        {
            await Expect(card.Locator("[data-feedback-saved]")).ToBeVisibleAsync();
        }
    }

    [Fact]
    public async Task Should_have_picked_goes_on_and_off()
    {
        await using var screen = await OpenAsync();
        await screen.ShowAsync("not-picked");

        await Screen.Button(screen.Missed, "should_have_picked").ClickAsync();
        await PressedAsync(screen.Missed, "should_have_picked");
        await screen.AnsweredAsync(1);
        await screen.Page.ReloadAsync();
        await PressedAsync(screen.Missed, "should_have_picked");
        await Screen.Button(screen.Missed, "should_have_picked").ClickAsync();

        await PressedAsync(screen.Missed, "should_have_picked", false);
        await screen.AnsweredAsync(1);
        Assert.Equal(
            [(FeedbackAction.ShouldHavePicked, null), (FeedbackAction.UndoShouldHavePicked, (RatingReason?)null)],
            await EventsAsync(screen));
    }

    /// <summary>The first request gets this status (0: no network), every later one reaches the server.</summary>
    private static async Task<Func<int>> FailFirstAsync(IPage page, int status)
    {
        var requests = 0;
        await page.RouteAsync("**/api/feedback", route => Interlocked.Increment(ref requests) > 1
            ? route.ContinueAsync()
            : status == 0 ? route.AbortAsync() : route.FulfillAsync(new() { Status = status }));
        return () => requests;
    }

    /// <summary>Holds the first request until the returned source is set.</summary>
    private static async Task<TaskCompletionSource> HoldFirstAsync(IPage page)
    {
        var release = new TaskCompletionSource();
        var requests = 0;
        await page.RouteAsync("**/api/feedback", async route =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                await release.Task;
            }

            await route.ContinueAsync();
        });
        return release;
    }

    private async Task<bool> ReadAsync(long pick)
    {
        await using var context = db.NewContext();
        return (await context.PickStates.SingleOrDefaultAsync(s => s.PickId == pick, Ct))?.ReadAt is not null;
    }

    private static Task<List<string>> SentActionsAsync(Screen screen) =>
        screen.Page.EvaluateAsync<List<string>>("window.sent.map(x => x.body.action)");

    private static async Task ReadShownAsync(ILocator card, bool read)
    {
        await PressedAsync(card, "mark_read", read);
        await Expect(Screen.Button(card, "mark_read")).ToHaveTextAsync(read ? "Read" : "Mark read", new() { UseInnerText = true });
    }

    /// <summary>A pick that the server already has as read, on the page.</summary>
    private async Task<Screen> OpenReadAsync()
    {
        var screen = await OpenAsync(clock: true);
        await screen.Reader.StateAsync(screen.Pick, read: true);
        await screen.Page.ReloadAsync();
        await screen.PauseAsync();
        return screen;
    }

    /// <summary>Runs the page's clock until that many requests are done, one second at a time.</summary>
    private static async Task RunUntilAsync(Screen screen, int answered)
    {
        for (var second = 0; second < 30; second++)
        {
            if (await screen.Page.EvaluateAsync<int>("window.sent.filter(x => x.done).length") >= answered)
            {
                break;
            }

            await screen.Page.Clock.RunForAsync(1000);
        }

        await screen.AnsweredAsync(answered);
    }

    [Fact]
    public async Task A_second_press_sets_a_pick_back_to_unread_on_the_card_its_copy_and_the_earlier_row()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();
        var count = screen.Page.Locator("[data-list=earlier]");
        var before = await count.InnerTextAsync();
        var sent = 0;

        foreach (var read in new[] { true, false })
        {
            foreach (var (tab, card) in new[] { ("all", screen.Card), ("earlier", screen.Row) })
            {
                await screen.ShowAsync(tab);
                await Screen.Button(card, "mark_read").ClickAsync();
                await ReadShownAsync(card, read);
                await screen.Page.Clock.RunForAsync(1000);
                await screen.AnsweredAsync(++sent);
            }

            await PressedAsync(screen.Copy, "mark_read", read); // its tab is hidden: no visible words to read
            await Expect(screen.Card).ToHaveAttributeAsync("data-read", read ? "true" : "false");
            await Expect(screen.Copy).ToHaveAttributeAsync("data-read", read ? "true" : "false");
            await Expect(screen.Row).ToHaveAttributeAsync("data-read", read ? "true" : "false");
            Assert.Equal(before, await count.InnerTextAsync());
            Assert.Equal(read, await ReadAsync(screen.Pick));
            Assert.Equal(read, await ReadAsync(screen.Earlier));
        }

        await screen.Page.ReloadAsync();
        await screen.ShowAsync("all");
        await ReadShownAsync(screen.Card, false);
        await Expect(screen.Card).ToHaveAttributeAsync("data-read", "false");
        await screen.ShowAsync("earlier");
        await ReadShownAsync(screen.Row, false);
    }

    [Fact]
    public async Task A_card_that_came_as_read_loses_the_look_at_once()
    {
        await using var screen = await OpenReadAsync();
        await Expect(screen.Card).ToHaveAttributeAsync("data-read", "true");

        await screen.PressAsync("mark_read");

        await Expect(screen.Card).ToHaveAttributeAsync("data-read", "false");
        Assert.Equal(0, await screen.SentAsync());
    }

    [Fact]
    public async Task Two_quick_presses_on_Read_send_the_last_one()
    {
        await using var screen = await OpenAsync(clock: true);
        await screen.PauseAsync();

        await screen.PressAsync("mark_read");
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);

        await screen.AnsweredAsync(1);
        Assert.Equal(["mark_unread"], await SentActionsAsync(screen));
        Assert.False(await ReadAsync(screen.Pick));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_a_slow_network_the_last_press_on_Read_is_the_one_stored(bool endsRead)
    {
        await using var screen = await (endsRead ? OpenReadAsync() : OpenAsync(clock: true));
        if (!endsRead)
        {
            await screen.PauseAsync();
        }

        var release = await HoldFirstAsync(screen.Page);
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        release.SetResult();

        await screen.AnsweredAsync(2);
        Assert.Equal(endsRead, await ReadAsync(screen.Pick));
        await ReadShownAsync(screen.Card, endsRead);
    }

    [Theory]
    [InlineData(503, 4)]
    [InlineData(400, 1)]
    public async Task An_unread_that_is_refused_puts_Read_and_the_look_back(int status, int tries)
    {
        await using var screen = await OpenReadAsync();
        await screen.Page.RouteAsync("**/api/feedback", route => route.FulfillAsync(new() { Status = status }));

        await screen.PressAsync("mark_read");
        await RunUntilAsync(screen, tries);

        await Expect(screen.Card.Locator("[data-feedback-error]")).ToBeVisibleAsync();
        await ReadShownAsync(screen.Card, true);
        await Expect(screen.Card).ToHaveAttributeAsync("data-read", "true");
        Assert.True(await ReadAsync(screen.Pick));
    }

    [Theory]
    [InlineData(503)]
    [InlineData(0)] // no network
    public async Task An_unread_waits_for_an_earlier_rating_that_has_to_be_sent_again(int status)
    {
        await using var screen = await OpenReadAsync();
        await FailFirstAsync(screen.Page, status);

        await screen.PressAsync("worth_it");
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1);
        await screen.Page.Clock.RunForAsync(1000);
        Assert.Equal(1, await screen.SentAsync()); // the unread waits
        await RunUntilAsync(screen, 3);

        Assert.Equal(["worth_it", "worth_it", "mark_unread"], await SentActionsAsync(screen));
        Assert.Equal(PickRating.WorthIt, await RatingAsync(screen.Pick));
        Assert.False(await ReadAsync(screen.Pick));
        await ReadShownAsync(screen.Card, false);
        await PressedAsync(screen.Card, "worth_it");
    }

    [Fact]
    public async Task A_rating_waits_for_an_unread_that_is_on_its_way()
    {
        await using var screen = await OpenReadAsync();
        var release = await HoldFirstAsync(screen.Page);

        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(5000);
        Assert.Equal(1, await screen.SentAsync());
        release.SetResult();

        await screen.AnsweredAsync(2);
        Assert.True(await ReadAsync(screen.Pick));
        Assert.Equal(PickRating.WorthIt, await RatingAsync(screen.Pick));
        await ReadShownAsync(screen.Card, true);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(0)] // no network
    public async Task A_rating_waits_also_while_an_earlier_unread_has_to_be_sent_again(int status)
    {
        await using var screen = await OpenReadAsync();
        await FailFirstAsync(screen.Page, status);

        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1);
        await screen.PressAsync("worth_it");
        await RunUntilAsync(screen, 3);

        Assert.Equal(["mark_unread", "mark_unread", "worth_it"], await SentActionsAsync(screen));
        Assert.True(await ReadAsync(screen.Pick)); // the rating was the last press
        await ReadShownAsync(screen.Card, true);
    }

    [Fact]
    public async Task Back_online_an_unread_and_a_later_rating_arrive_in_the_order_of_the_presses()
    {
        await using var screen = await OpenReadAsync();
        await screen.Page.RouteAsync("**/api/feedback", route => route.AbortAsync());
        await screen.PressAsync("mark_read");
        await screen.PressAsync("worth_it");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1); // only the unread was tried
        await screen.Page.UnrouteAsync("**/api/feedback");

        await screen.Page.EvaluateAsync("window.dispatchEvent(new Event('online'))");

        await screen.AnsweredAsync(3);
        Assert.Equal(["mark_unread", "mark_unread", "worth_it"], await SentActionsAsync(screen));
        Assert.True(await ReadAsync(screen.Pick));
    }

    [Fact]
    public async Task A_rating_pressed_again_while_the_unread_waits_for_it_does_not_leave_both_waiting()
    {
        await using var screen = await OpenReadAsync();
        await FailFirstAsync(screen.Page, 503);

        await screen.PressAsync("worth_it");
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1); // the rating failed; the unread waits for it
        await screen.PressAsync("not_interested");
        await screen.ReasonAsync("shallow"); // now the rating is the later press
        await RunUntilAsync(screen, 3);

        Assert.Equal(["worth_it", "mark_unread", "not_interested"], await SentActionsAsync(screen));
        Assert.Equal(PickRating.NotInterested, await RatingAsync(screen.Pick));
        Assert.True(await ReadAsync(screen.Pick));
    }

    [Fact]
    public async Task Leaving_the_page_sends_a_waiting_rating_and_unread_at_once()
    {
        await using var screen = await OpenReadAsync();
        var release = await HoldFirstAsync(screen.Page);

        await screen.PressAsync("worth_it");
        await screen.PressAsync("mark_read");
        await LeaveAsync(screen.Page);

        Assert.Equal(["worth_it", "mark_unread"], await SentActionsAsync(screen)); // before the rating has its answer
        Assert.True(await screen.Page.EvaluateAsync<bool>("window.sent.every(x => x.keepalive)"));
        release.SetResult();
        await screen.AnsweredAsync(2); // which of the two the server takes first is open
    }

    [Fact]
    public async Task Opening_the_article_after_an_unread_marks_it_read_again()
    {
        await using var screen = await OpenReadAsync();
        await screen.PressAsync("mark_read");
        await screen.Page.Clock.RunForAsync(1000);
        await screen.AnsweredAsync(1);

        await screen.Card.Locator("h2 a").ClickAsync(new() { Button = MouseButton.Middle });
        await screen.Page.Clock.RunForAsync(1000);

        await screen.AnsweredAsync(2);
        await ReadShownAsync(screen.Card, true);
        await Expect(screen.Card).ToHaveAttributeAsync("data-read", "true");
        Assert.True(await ReadAsync(screen.Pick));
    }
}
