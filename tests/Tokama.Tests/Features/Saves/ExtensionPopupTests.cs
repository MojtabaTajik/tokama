using System.Text.Json;
using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Saves;

/// <summary>The popup: what it sends, and what it says for each answer.</summary>
public sealed class ExtensionPopupTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string _savedBody = """{"id":7,"state":"saved"}""";

    private static readonly object _article = new { url = "https://example.org/a", title = "<img src=x onerror=alert(1)>", text = new string('a', 300) };

    private Task<ExtensionPage> OpenAsync(string? code = ExtensionPage.Code, object? tab = null) =>
        ExtensionPage.OpenAsync(browser, "popup.html", code, tab ?? _article);

    private static ILocator View(ExtensionPage popup) => popup.Page.Locator("#view");

    private static ILocator Title(ExtensionPage popup) => popup.Page.Locator("#view .notice__title");

    private static Task ClickAsync(ExtensionPage popup, string button) => popup.PressAsync(button);

    [Fact]
    public async Task Nothing_is_read_or_sent_before_the_click_and_then_only_the_page()
    {
        await using var popup = await OpenAsync();
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);
        await popup.Page.Context.AddCookiesAsync([new Cookie { Name = "tokama", Value = "session", Url = ExtensionPage.Address + "/" }]);
        await Expect(popup.Page.GetByText(
            "Saving sends this page’s address, title and text to Tokama. Your next digest summarizes it with AI, on your own API key."))
            .ToBeVisibleAsync();
        // Opening looks for sounds on the page, and for nothing else.
        await popup.Page.WaitForFunctionAsync("() => window.asked.scripts === 2");
        Assert.Equal(["sounds.js"], await popup.AskedAsync("files"));
        Assert.Empty(popup.Requests);

        await ClickAsync(popup, "Save this page");

        // The page's title is shown as text, not as markup.
        await Expect(popup.Page.Locator("#view [data-slot=page]")).ToHaveTextAsync("<img src=x onerror=alert(1)>");
        await Expect(popup.Page.Locator("img")).ToHaveCountAsync(0);
        var request = Assert.Single(popup.Requests);
        Assert.Equal(("POST", ExtensionPage.Address + "/api/saves"), (request.Method, request.Url));
        var headers = await request.AllHeadersAsync();
        Assert.Equal($"Bearer {ExtensionPage.Code}", headers["authorization"]);
        Assert.False(headers.ContainsKey("cookie"));
        using var body = JsonDocument.Parse(request.PostData!);
        Assert.Equal(["kind", "text", "title", "url"], body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("page", body.RootElement.GetProperty("kind").GetString());
        await Expect(popup.Page.GetByRole(AriaRole.Link, new() { Name = "Open Saved" })).ToHaveAttributeAsync("href", ExtensionPage.Address + "/saved");
    }

    [Theory]
    [InlineData(200, """{"id":7,"state":"already_saved"}""", null, "Already saved", "This page is in your Saved list or its archive.")]
    [InlineData(200, "<html>Log in to the hotel network</html>", null, "Not saved", "couldn’t be reached")]
    [InlineData(201, "<html></html>", null, "Not saved", "couldn’t be reached")]
    [InlineData(400, null, null, "This page can’t be saved", "Tokama saves web pages.")]
    [InlineData(403, null, null, "Not saved", "couldn’t be reached")]
    [InlineData(413, null, null, "This page is too large to save", "")]
    [InlineData(429, """{"limit":30}""", "18000", "That’s 30 saves today", "30 a day is the most. You can save again in about 5 hours.")]
    [InlineData(429, """{"limit":30}""", "3600", "That’s 30 saves today", "You can save again in about 1 hour.")]
    [InlineData(429, """{"limit":30}""", "1470", "That’s 30 saves today", "You can save again in 25 minutes.")]
    [InlineData(429, null, "60", "Not saved", "Too many requests from your network. Try again in a minute.")]
    [InlineData(500, null, null, "Not saved", "Tokama couldn’t save this. Try again in a minute.")]
    [InlineData(503, "<html></html>", null, "Not saved", "Tokama couldn’t save this.")]
    [InlineData(0, null, null, "Not saved", "No answer from tokama.example:8080. Is Tokama running?")]
    public async Task Each_answer_has_its_state(int status, string? body, string? retryAfter, string title, string text)
    {
        await using var popup = await OpenAsync();
        popup.Answer = _ => status == 0 ? null : ExtensionPage.Reply(status, body, retryAfter);

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync(title);
        await Expect(View(popup)).ToContainTextAsync(text);
        Assert.Equal(ExtensionPage.Code, await popup.StoredCodeAsync());
    }

    // Only silence says that the address may be old. Tokama's own answer, also a bad one, does not.
    [Theory]
    [InlineData(0, null, true)]
    [InlineData(502, null, true)]
    [InlineData(500, "1", false)]
    [InlineData(403, "1", false)]
    public async Task The_way_to_a_new_address_is_offered_when_nothing_answers(int status, string? level, bool offered)
    {
        await using var popup = await OpenAsync();
        popup.Answer = _ => status == 0 ? null : ExtensionPage.Reply(status, level: level);

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync("Not saved");
        var button = popup.Page.GetByRole(AriaRole.Button, new() { Name = "Tokama has a new address" });
        await Expect(button).ToHaveCountAsync(offered ? 1 : 0);
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Try again" })).ToBeVisibleAsync();
        if (offered)
        {
            await popup.PressAsync("Tokama has a new address");
            await popup.Page.WaitForFunctionAsync("() => window.asked.options === 1");
        }
    }

    private static object Video(params object[] segments) => new { url = YouTubePage.Address, title = "A video", segments };

    [Fact]
    public async Task A_page_that_moved_to_another_video_sends_nothing()
    {
        await using var popup = await OpenAsync(tab: new { url = YouTubePage.Address, changed = true });

        await ClickAsync(popup, "Save this page");

        await Expect(View(popup)).ToContainTextAsync("Try again when it has finished loading.");
        Assert.Empty(popup.Requests);
    }

    [Fact]
    public async Task A_video_is_sent_as_its_transcript_and_read_by_the_video_reader()
    {
        await using var popup = await OpenAsync(tab: Video(new { t = 12, text = new string('a', 150) }, new { t = 20, text = new string('b', 150) }));
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync("Saved");
        using var body = JsonDocument.Parse(Assert.Single(popup.Requests).PostData!);
        Assert.Equal(["kind", "segments", "title", "url"], body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("video", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal(20, body.RootElement.GetProperty("segments")[1].GetProperty("t").GetInt32());
        Assert.Equal(["youtube.js"], await popup.Page.EvaluateAsync<string[]>("() => window.asked.files"));
    }

    [Fact]
    public async Task A_video_without_a_transcript_can_be_saved_as_a_link_and_Try_again_repeats_that()
    {
        await using var popup = await OpenAsync(tab: Video());
        await ClickAsync(popup, "Save this page");
        await Expect(Title(popup)).ToHaveTextAsync("This video has no transcript");
        Assert.Empty(popup.Requests);
        await ClickAsync(popup, "Save the link only");
        await Expect(View(popup)).ToContainTextAsync("No answer from tokama.example:8080.");
        var reads = await popup.Page.EvaluateAsync<int>("() => window.asked.scripts");
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);

        await ClickAsync(popup, "Try again");

        await Expect(Title(popup)).ToHaveTextAsync("Saved as a link");
        Assert.Equal(reads, await popup.Page.EvaluateAsync<int>("() => window.asked.scripts"));
        using var body = JsonDocument.Parse(popup.Requests[^1].PostData!);
        Assert.Equal("page", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal(YouTubePage.Address, body.RootElement.GetProperty("url").GetString());
        Assert.Equal("", body.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_page_with_little_text_is_saved_as_a_link()
    {
        await using var popup = await OpenAsync(tab: new { url = "https://example.org/a", title = "t", text = "short" + new string(' ', 300) });
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync("Saved as a link");
    }

    [Theory]
    [InlineData("refused")]
    [InlineData(null)]
    public async Task A_tab_that_cannot_be_read_sends_nothing(string? tab)
    {
        // Null: extract() said that the tab is not a page.
        await using var popup = await ExtensionPage.OpenAsync(browser, "popup.html", tab: tab);

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync("This page can’t be saved");
        Assert.Empty(popup.Requests);
    }

    [Fact]
    public async Task A_refused_code_is_deleted_and_Connect_opens_the_options_page()
    {
        await using var popup = await OpenAsync();
        popup.Answer = _ => ExtensionPage.Reply(401);

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync("This browser isn’t connected any more");
        Assert.Null(await popup.StoredCodeAsync());
        Assert.Equal([ExtensionPage.Pattern], await popup.AskedAsync("removed"));
        await ClickAsync(popup, "Connect");

        Assert.Equal(1, await popup.Page.EvaluateAsync<int>("() => window.asked.options"));
    }

    [Fact]
    public async Task Without_a_code_the_popup_offers_only_Connect()
    {
        await using var popup = await OpenAsync(code: null);

        await Expect(popup.Page.GetByText("Connect this browser to your Tokama")).ToBeVisibleAsync();
        await Expect(popup.Page.GetByRole(AriaRole.Button)).ToHaveCountAsync(1);
        await Expect(popup.Page.GetByText("Saving sends")).ToBeHiddenAsync();
    }

    // The first Undo gets no answer; "Try again" finds nothing. The popup's clock says what that means.
    [Theory]
    [InlineData(9, "Removed", "This page isn’t saved.")]
    [InlineData(10, "Not removed", "More than 10 minutes have passed. Delete it on your Saved page.")]
    public async Task An_Undo_that_finds_nothing_is_read_by_the_time_since_the_save(int minutes, string title, string text)
    {
        await using var popup = await OpenAsync();
        await popup.Page.Clock.InstallAsync();
        popup.Answer = r => r.Method == "POST" ? ExtensionPage.Reply(201, _savedBody) : null;
        await ClickAsync(popup, "Save this page");
        await ClickAsync(popup, "Undo");
        await Expect(View(popup)).ToContainTextAsync("Tokama couldn’t be reached.");
        popup.Answer = _ => ExtensionPage.Reply(404);
        await popup.Page.Clock.FastForwardAsync(minutes * 60_000);

        await ClickAsync(popup, "Try again");

        await Expect(Title(popup)).ToHaveTextAsync(title);
        await Expect(View(popup)).ToContainTextAsync(text);
        Assert.Equal(["POST", "DELETE", "DELETE"], popup.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task A_tab_that_takes_too_long_to_read_sends_nothing_even_when_it_answers_later()
    {
        await using var popup = await OpenAsync();
        await popup.Page.Clock.InstallAsync();
        await popup.Page.EvaluateAsync("() => { window.loading = new Promise((done) => { window.loaded = done; }); }");
        await ClickAsync(popup, "Save this page");
        await popup.Page.Clock.FastForwardAsync(9_000);
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Saving…" })).ToBeDisabledAsync();

        await popup.Page.Clock.FastForwardAsync(1_000);

        await Expect(View(popup)).ToContainTextAsync("This page took too long to read. Try again when it has finished loading.");
        await popup.Page.EvaluateAsync("() => { window.loaded(); window.loading = null; }");
        await popup.Page.Clock.RunForAsync(1_000);
        await Expect(Title(popup)).ToHaveTextAsync("Not saved");
        Assert.Empty(popup.Requests);
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);
        await ClickAsync(popup, "Try again");
        await Expect(Title(popup)).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task Undo_clicked_twice_sends_one_request()
    {
        await using var popup = await OpenAsync();
        popup.Answer = r => r.Method == "POST" ? ExtensionPage.Reply(201, _savedBody) : ExtensionPage.Reply(204);
        await ClickAsync(popup, "Save this page");
        await Expect(Title(popup)).ToHaveTextAsync("Saved");
        var answer = new TaskCompletionSource();
        popup.Hold = answer.Task;
        var undo = popup.Page.GetByRole(AriaRole.Button, new() { Name = "Undo" });
        await popup.Page.WaitForTimeoutAsync(550);

        await undo.DblClickAsync();

        await Expect(undo).ToBeDisabledAsync();
        answer.SetResult();
        await Expect(Title(popup)).ToHaveTextAsync("Removed");
        Assert.Equal(["POST", "DELETE"], popup.Requests.Select(r => r.Method));
    }

    // The page's clock stands still, so no time has passed since the popup opened, however slow this machine is.
    [Fact]
    public async Task The_view_the_popup_opens_with_takes_a_press_at_once()
    {
        await using var popup = await OpenAsync();
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);
        var save = popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" });
        await Expect(save).ToBeVisibleAsync();
        await popup.Page.EvaluateAsync("() => { performance.now = () => 0; }");

        await save.ClickAsync();

        await Expect(Title(popup)).ToHaveTextAsync("Saved");
        Assert.Equal(["POST"], popup.Requests.Select(r => r.Method));
    }

    // The pressed button's place holds another button in the next view. The page's clock is stopped, so that the
    // second click comes 250 ms after the view appeared however slow this machine is.
    [Theory]
    [InlineData(true, "Undo", "Removed", "Save this page", "POST DELETE POST")]
    [InlineData(false, "Try again", "Saved", "Undo", "POST POST DELETE")]
    public async Task The_second_click_of_a_double_click_presses_nothing(
        bool saved, string pressed, string title, string next, string requests)
    {
        await using var popup = await OpenAsync();
        await popup.Page.Clock.InstallAsync();
        // Tokama's own error: its view has one button, where the view after silence has two.
        popup.Answer = _ => saved ? ExtensionPage.Reply(201, _savedBody) : ExtensionPage.Reply(500);
        await ClickAsync(popup, "Save this page");
        var button = popup.Page.GetByRole(AriaRole.Button, new() { Name = pressed });
        await Expect(button).ToBeVisibleAsync();
        popup.Answer = r => r.Method == "POST" ? ExtensionPage.Reply(201, _savedBody) : ExtensionPage.Reply(204);
        await popup.Page.Clock.PauseAtAsync(await popup.Page.EvaluateAsync<string>("() => new Date(Date.now() + 60000).toISOString()"));
        var box = (await button.BoundingBoxAsync())!;
        // A point that both views give to a button: the upper part of the pressed one.
        float x = box.X + (box.Width / 2), y = box.Y + (box.Height / 4);
        await popup.Page.Mouse.ClickAsync(x, y);
        await Expect(Title(popup)).ToHaveTextAsync(title);
        await popup.Page.Clock.RunForAsync(250);
        // Another button of the new view is now under the pointer.
        Assert.Equal(next, await popup.Page.EvaluateAsync<string>("p => document.elementFromPoint(p[0], p[1]).closest('button')?.textContent.trim()", new[] { x, y }));

        await popup.Page.Mouse.DownAsync(new() { ClickCount = 2 });
        await popup.Page.Mouse.UpAsync(new() { ClickCount = 2 });

        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = next })).ToBeEnabledAsync();
        await Expect(Title(popup)).ToHaveTextAsync(title);
        await popup.Page.Clock.RunForAsync(350);
        await popup.Page.Mouse.ClickAsync(x, y);
        await Expect(Title(popup)).Not.ToHaveTextAsync(title);
        Assert.Equal(requests, string.Join(' ', popup.Requests.Select(r => r.Method)));
    }

    [Fact]
    public async Task The_second_click_of_a_double_click_opens_no_link_either()
    {
        await using var popup = await OpenAsync();
        await popup.Page.Clock.InstallAsync();
        popup.Answer = _ => ExtensionPage.Reply(500);
        await ClickAsync(popup, "Save this page");
        var retry = popup.Page.GetByRole(AriaRole.Button, new() { Name = "Try again" });
        await Expect(retry).ToBeVisibleAsync();
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);
        await popup.Page.Clock.PauseAtAsync(await popup.Page.EvaluateAsync<string>("() => new Date(Date.now() + 60000).toISOString()"));
        var box = (await retry.BoundingBoxAsync())!;
        // "Open Saved" stands where the left part of "Try again" was.
        float x = box.X + 20, y = box.Y + (box.Height / 4);
        await popup.Page.Mouse.ClickAsync(x, y);
        await Expect(Title(popup)).ToHaveTextAsync("Saved");
        // Counts the clicks that would open the link, and keeps the test on this page.
        await popup.Page.EvaluateAsync(
            "() => { window.opened = 0; document.addEventListener('click', e => { window.opened += e.target.closest('a') && !e.defaultPrevented ? 1 : 0; e.preventDefault(); }); }");

        await popup.Page.Clock.RunForAsync(250);
        await popup.Page.Mouse.ClickAsync(x, y);
        Assert.Equal(0, await popup.Page.EvaluateAsync<int>("window.opened"));

        await popup.Page.Clock.RunForAsync(350);
        await popup.Page.Mouse.ClickAsync(x, y);
        Assert.Equal(1, await popup.Page.EvaluateAsync<int>("window.opened"));
    }

    [Fact]
    public async Task A_keyboard_save_leaves_the_focus_on_the_status_line_where_a_held_Enter_presses_nothing()
    {
        await using var popup = await OpenAsync();
        popup.Answer = r => r.Method == "POST" ? ExtensionPage.Reply(201, _savedBody) : ExtensionPage.Reply(204);
        var save = popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" });
        await Expect(save).ToBeVisibleAsync();
        await popup.Page.WaitForTimeoutAsync(550);
        await save.FocusAsync();

        await popup.Page.Keyboard.DownAsync("Enter");
        await Expect(Title(popup)).ToHaveTextAsync("Saved");
        await popup.Page.WaitForTimeoutAsync(550);
        // A second down without an up is the key repeating.
        await popup.Page.Keyboard.DownAsync("Enter");
        await popup.Page.Keyboard.UpAsync("Enter");

        await Expect(popup.Page.Locator("#view [role=status]")).ToBeFocusedAsync();
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Undo" })).ToBeEnabledAsync();
        Assert.Equal(["POST"], popup.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task A_request_without_an_answer_ends_after_30_seconds()
    {
        await using var popup = await OpenAsync();
        // The limit is recorded and shortened: the test clock cannot move the browser's own timer.
        await popup.Page.EvaluateAsync(
            "() => { const real = AbortSignal.timeout.bind(AbortSignal); AbortSignal.timeout = (ms) => { window.asked.limit = ms; return real(100); }; }");
        var never = new TaskCompletionSource();
        popup.Hold = never.Task;

        await ClickAsync(popup, "Save this page");

        await Expect(View(popup)).ToContainTextAsync("No answer from tokama.example:8080.");
        Assert.Equal(30_000, await popup.Page.EvaluateAsync<int>("() => window.asked.limit"));
        never.SetResult();
    }

    // A redirect could take the code to another address.
    [Fact]
    public async Task A_redirect_is_not_followed()
    {
        await using var popup = await OpenAsync();
        var urls = new List<string>();
        popup.Page.Request += (_, request) => urls.Add(request.Url);
        popup.Answer = _ => new RouteFulfillOptions
        {
            Status = 307,
            Headers = new Dictionary<string, string> { ["Location"] = "https://elsewhere.invalid/api/saves" },
        };

        await ClickAsync(popup, "Save this page");

        await Expect(Title(popup)).ToHaveTextAsync("Not saved");
        Assert.DoesNotContain(urls, u => u.Contains("elsewhere.invalid", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(204, "Removed", "This page isn’t saved.")]
    [InlineData(500, "Not removed", "Tokama couldn’t remove this. Try again in a minute.")]
    public async Task Undo_deletes_the_save_it_made(int status, string title, string text)
    {
        await using var popup = await OpenAsync();
        popup.Answer = r => r.Method == "POST" ? ExtensionPage.Reply(201, _savedBody) : ExtensionPage.Reply(status);
        await ClickAsync(popup, "Save this page");

        await ClickAsync(popup, "Undo");

        await Expect(Title(popup)).ToHaveTextAsync(title);
        await Expect(View(popup)).ToContainTextAsync(text);
        Assert.Equal(("DELETE", ExtensionPage.Address + "/api/saves/7"), (popup.Requests[1].Method, popup.Requests[1].Url));
        if (status == 204)
        {
            popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);
            await ClickAsync(popup, "Save this page");
            await Expect(Title(popup)).ToHaveTextAsync("Saved");
        }
        else if (status == 500)
        {
            popup.Answer = _ => ExtensionPage.Reply(204);
            await ClickAsync(popup, "Try again");
            await Expect(Title(popup)).ToHaveTextAsync("Removed");
        }
    }

    private const string _lost = "Chrome no longer lets this extension reach your Tokama.";

    [Fact]
    public async Task The_links_lead_to_the_stored_address()
    {
        await using var popup = await OpenAsync();
        popup.Answer = _ => ExtensionPage.Reply(201, _savedBody);

        await ClickAsync(popup, "Save this page");

        await Expect(popup.Page.GetByRole(AriaRole.Link, new() { Name = "Open Saved" }))
            .ToHaveAttributeAsync("href", ExtensionPage.Address + "/saved");
    }

    // The extension is served as one for level 3, so that there is a level on each side. The level is judged before the
    // status; in range, each status has its own view.
    [Theory]
    [InlineData(null, "Not saved", "Not saved", "Not saved")]
    [InlineData("x", "Not saved", "Not saved", "Not saved")]
    [InlineData("1", "Update Tokama", "Update Tokama", "Update Tokama")]
    [InlineData("2", "Saved", "This browser isn’t connected any more", "Not saved")]
    [InlineData("3", "Saved", "This browser isn’t connected any more", "Not saved")]
    [InlineData("4", "Update the extension", "Update the extension", "Update the extension")]
    public async Task The_level_of_an_answer_is_judged_before_its_status(string? level, string at201, string at401, string at500)
    {
        foreach (var (status, title) in new[] { (201, at201), (401, at401), (500, at500) })
        {
            await using var popup = await ExtensionPage.OpenAsync(browser, "popup.html", tab: _article, level: 3, ownLevel: 3);
            popup.Answer = _ => ExtensionPage.Reply(status, _savedBody, level: level);

            await ClickAsync(popup, "Save this page");

            await Expect(Title(popup)).ToHaveTextAsync(title);
            var named = int.TryParse(level, out var number);
            // Only Tokama's own refusal, at a level the extension knows, ends the connection.
            var forgotten = status == 401 && named && number is 2 or 3;
            Assert.Equal(forgotten ? null : ExtensionPage.Code, await popup.StoredCodeAsync());
            // A forgotten connection takes its level with it.
            int? stored = forgotten ? null : named ? number : 3;
            Assert.Equal(stored, await popup.Page.EvaluateAsync<int?>("() => window.stored.level ?? null"));
        }
    }

    [Theory]
    [InlineData(1, "Update Tokama", "Open Settings, About", "/settings/about")]
    [InlineData(4, "Update the extension", "Open Settings, Extension", "/settings/extension")]
    public async Task A_stored_level_out_of_range_shows_the_update_and_asks_once(int level, string title, string button, string path)
    {
        await using var popup = await ExtensionPage.OpenAsync(browser, "popup.html", level: level, ownLevel: 3);

        await Expect(Title(popup)).ToHaveTextAsync(title);
        await ClickAsync(popup, button);

        Assert.Equal([ExtensionPage.Address + path], await popup.AskedAsync("opened"));
        // The one request that notices an update. It names the browser, or the server would forget the name.
        var request = Assert.Single(popup.Requests);
        Assert.Equal(("POST", ExtensionPage.Address + "/api/saves/connection"), (request.Method, request.Url));
        Assert.Equal("""{"browser":"Microsoft Edge","system":"macOS"}""", request.PostData);
    }

    [Fact]
    public async Task After_an_update_the_popup_offers_Save_again()
    {
        await using var popup = await ExtensionPage.OpenAsync(browser, "popup.html", level: 3, answer: _ => ExtensionPage.Reply(204));

        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" })).ToBeVisibleAsync();
        Assert.Equal(1, await popup.Page.EvaluateAsync<int>("() => window.stored.level"));
    }

    [Fact]
    public async Task Without_the_permission_nothing_is_sent_and_Allow_again_asks_for_the_stored_address()
    {
        await using var popup = await ExtensionPage.OpenAsync(browser, "popup.html", tab: _article, permitted: false);
        await Expect(View(popup)).ToContainTextAsync(_lost);
        await popup.Page.EvaluateAsync("() => { window.allow = false; }");
        var allow = popup.Page.GetByRole(AriaRole.Button, new() { Name = "Allow again" });

        await ClickAsync(popup, "Allow again");

        await Expect(allow).ToBeEnabledAsync();
        await Expect(View(popup)).ToContainTextAsync(_lost);

        await popup.Page.EvaluateAsync("() => { window.allow = true; }");
        await ClickAsync(popup, "Allow again");

        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" })).ToBeVisibleAsync();
        Assert.Equal([ExtensionPage.Pattern, ExtensionPage.Pattern], await popup.AskedAsync("requested"));
        Assert.True(await popup.Page.EvaluateAsync<bool>("() => window.asked.inEvent"));
        Assert.Empty(popup.Requests);
        Assert.Equal(ExtensionPage.Code, await popup.StoredCodeAsync());
    }

    [Fact]
    public async Task A_permission_taken_away_while_the_popup_is_open_sends_nothing()
    {
        await using var popup = await OpenAsync();
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" })).ToBeVisibleAsync();
        await popup.Page.EvaluateAsync("() => { window.granted = []; }");

        await ClickAsync(popup, "Save this page");

        await Expect(View(popup)).ToContainTextAsync(_lost);
        Assert.Empty(popup.Requests);
    }
}
