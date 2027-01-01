using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Saves;

/// <summary>The options page: the connection text, Chrome's permission for its one address, and the exchange of the code.</summary>
public sealed class ExtensionConnectTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string _new = "tks_TheCodeThatTheExchangeAnswersWith0123456789";
    private const string _exchange = $$"""{"code":"{{_new}}"}""";
    private const string _text = ExtensionPage.Address + "/#" + ExtensionPage.Code;

    private const string _notAText = "That isn’t a connection text. Copy it again under Settings, Extension, in your Tokama.";
    private const string _notAllowed =
        "Chrome didn’t allow it, so nothing is connected. Press Connect again and choose Allow. Save to Tokama asks for this one address only.";
    private const string _refused =
        "Your Tokama doesn’t accept this text. Each one works once, for 15 minutes. Make a new one under Settings, Extension. " +
        "If you didn’t use this one yourself, look at the browsers listed there and remove any that isn’t yours.";
    private const string _noAnswer = "No answer from tokama.example:8080. Is Tokama running, and can this computer reach it?";

    private Task<ExtensionPage> OpenAsync(string? code = null, bool permitted = true, string brand = "Microsoft Edge") =>
        ExtensionPage.OpenAsync(browser, "options.html", code, permitted: permitted, brand: brand);

    private static ILocator Field(ExtensionPage page) => page.Page.GetByLabel("Connection text");

    private static ILocator Connected(ExtensionPage page) => page.Page.GetByText("This browser is connected to your Tokama");

    private static async Task PasteAsync(ExtensionPage page, string text)
    {
        await Field(page).FillAsync(text);
        await page.Page.GetByRole(AriaRole.Button, new() { Name = "Connect" }).ClickAsync();
    }

    [Theory]
    [InlineData("http://tokama.example:8080/#CODE", "http://tokama.example:8080", "http://tokama.example:8080/*")]
    [InlineData("https://tokama.example/#CODE", "https://tokama.example", "https://tokama.example:443/*")]
    [InlineData("http://tokama.example/#CODE", "http://tokama.example", "http://tokama.example:80/*")]
    [InlineData("http://tokama.example:80/#CODE", "http://tokama.example", "http://tokama.example:80/*")]
    [InlineData("https://tokama.example:8443/#CODE", "https://tokama.example:8443", "https://tokama.example:8443/*")]
    [InlineData("  HTTP://Nas:8080/#CODE \n", "http://nas:8080", "http://nas:8080/*")]
    [InlineData("http://my_nas/#CODE", "http://my_nas", "http://my_nas:80/*")]
    [InlineData("http://192.0.2.50:8080/#CODE", "http://192.0.2.50:8080", "http://192.0.2.50:8080/*")]
    [InlineData("http://[::1]:8080/#CODE", "http://[::1]:8080", "http://[::1]:8080/*")]
    [InlineData("http://[fd00::12]/#CODE", "http://[fd00::12]", "http://[fd00::12]:80/*")]
    public async Task A_connection_text_gives_its_address_and_the_permission_for_that_alone(string text, string address, string pattern)
    {
        await using var page = await OpenAsync();

        var read = await page.Page.EvaluateAsync<string[]?>(
            "async text => { const { readText, pattern } = await import('./tokama.js'); const read = readText(text); return read && [read.address, read.code, pattern(read.address)]; }",
            text.Replace("CODE", ExtensionPage.Code, StringComparison.Ordinal));

        Assert.Equal([address, ExtensionPage.Code, pattern], read!);
    }

    // "*" is valid in a URL, and would become a permission for every website.
    [Theory]
    [InlineData("http://*/#CODE")]
    [InlineData("http://*.com/#CODE")]
    [InlineData("http://*.example.com:8080/#CODE")]
    [InlineData("http://%2A/#CODE")]
    [InlineData("http://user@tokama.example/#CODE")]
    [InlineData("http://user:pass@tokama.example/#CODE")]
    [InlineData("http://tokama.example/saved#CODE")]
    [InlineData("http://tokama.example/?a=1#CODE")]
    [InlineData("ftp://tokama.example/#CODE")]
    [InlineData("chrome://extensions/#CODE")]
    [InlineData("tokama.example/#CODE")]
    [InlineData("http://tokama.example/")]
    [InlineData("http://tokama.example/#tks_short")]
    [InlineData("http://tokama.example/#CODEx")]
    [InlineData("CODE")]
    [InlineData("http://tokama.example/#CODE http://other.example/#CODE")]
    [InlineData("LONG")]
    [InlineData("")]
    public async Task Anything_else_is_no_connection_text_and_asks_Chrome_for_nothing(string text)
    {
        await using var page = await OpenAsync();
        // 301 characters that are right in every other way.
        var long301 = $"http://{new string('a', 301 - ExtensionPage.Code.Length - 9)}/#{ExtensionPage.Code}";

        await PasteAsync(page, text == "LONG" ? long301 : text.Replace("CODE", ExtensionPage.Code, StringComparison.Ordinal));

        await Expect(page.Page.GetByText(_notAText)).ToBeVisibleAsync();
        Assert.Empty(await page.AskedAsync("requested"));
        Assert.Empty(page.Requests);
    }

    [Fact]
    public async Task Connect_asks_Chrome_first_then_trades_the_code_for_one_of_its_own()
    {
        await using var page = await OpenAsync();
        page.Answer = _ => ExtensionPage.Reply(200, _exchange);
        await page.Page.EvaluateAsync("() => { window.ask = new Promise((answer) => { window.answer = answer; }); }");

        await PasteAsync(page, $"  {_text} ");

        await Expect(page.Page.GetByRole(AriaRole.Button, new() { Name = "Waiting for Chrome…" })).ToBeDisabledAsync();
        Assert.Equal([ExtensionPage.Pattern], await page.AskedAsync("requested"));
        Assert.True(await page.Page.EvaluateAsync<bool>("() => window.asked.inEvent"));
        // Nothing leaves before the permission is there.
        Assert.Empty(page.Requests);

        await page.Page.EvaluateAsync("() => window.answer(true)");

        await Expect(Connected(page)).ToBeVisibleAsync();
        await Expect(page.Page.GetByText("tokama.example:8080")).ToBeVisibleAsync();
        await Expect(Field(page)).ToBeHiddenAsync();
        await Expect(page.Page.GetByRole(AriaRole.Link, new() { Name = "Settings, Extension" }))
            .ToHaveAttributeAsync("href", ExtensionPage.Address + "/settings/extension");
        Assert.Equal(
            ["address=" + ExtensionPage.Address, "code=" + _new, "level=1"],
            await page.Page.EvaluateAsync<string[]>("() => Object.entries(window.stored).map(([key, value]) => `${key}=${value}`).sort()"));
        var request = Assert.Single(page.Requests);
        Assert.Equal(("POST", ExtensionPage.Address + "/api/saves/connection"), (request.Method, request.Url));
        Assert.Equal("""{"browser":"Microsoft Edge","system":"macOS"}""", request.PostData);
        var headers = await request.AllHeadersAsync();
        Assert.Equal("Bearer " + ExtensionPage.Code, headers["authorization"]);
        Assert.DoesNotContain("cookie", headers.Keys);
        Assert.Empty(await page.AskedAsync("removed"));

        await page.Page.GetByRole(AriaRole.Button, new() { Name = "Disconnect" }).ClickAsync();

        await Expect(page.Page.GetByText("Disconnected", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Connected(page)).ToBeHiddenAsync();
        await Expect(Field(page)).ToHaveValueAsync("");
        Assert.Empty(await page.Page.EvaluateAsync<string[]>("() => Object.keys(window.stored)"));
        Assert.Equal([ExtensionPage.Pattern], await page.AskedAsync("removed"));
        Assert.Single(page.Requests);
    }

    // Tokama and the extension are updated apart: the text is used up by then, so the browser connects.
    [Fact]
    public async Task A_level_out_of_range_still_connects()
    {
        await using var page = await OpenAsync();
        page.Answer = _ => ExtensionPage.Reply(200, _exchange, level: "7");

        await PasteAsync(page, _text);

        await Expect(Connected(page)).ToBeVisibleAsync();
        Assert.Equal(7, await page.Page.EvaluateAsync<int>("() => window.stored.level"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData("throws")]
    public async Task A_refused_permission_stores_and_sends_nothing_and_the_button_asks_again(object answer)
    {
        await using var page = await OpenAsync();
        await page.Page.EvaluateAsync("answer => { window.allow = answer; }", answer);

        await PasteAsync(page, _text);

        await Expect(page.Page.GetByText(_notAllowed)).ToBeVisibleAsync();
        await Expect(Field(page)).ToHaveValueAsync(_text);
        Assert.Null(await page.StoredCodeAsync());
        await page.Page.GetByRole(AriaRole.Button, new() { Name = "Connect" }).ClickAsync();
        await Poll(async () => (await page.AskedAsync("requested")).Length == 2);
        Assert.Empty(page.Requests);
    }

    // A status of 0 is no answer at all.
    [Theory]
    [InlineData(401, "1", null, _refused)]
    [InlineData(401, null, null, _noAnswer)]
    [InlineData(200, null, _exchange, _noAnswer)]
    [InlineData(200, "1", "{}", _noAnswer)]
    [InlineData(200, "1", """{"code":"<b>"}""", _noAnswer)]
    [InlineData(200, "1", "<html>Log in to the hotel network</html>", _noAnswer)]
    [InlineData(204, "1", null, _noAnswer)]
    [InlineData(404, "1", null, _noAnswer)]
    [InlineData(429, "1", null, _noAnswer)]
    [InlineData(500, "1", null, _noAnswer)]
    [InlineData(0, null, null, _noAnswer)]
    public async Task A_failed_exchange_stores_nothing_and_gives_the_permission_back(int status, string? level, string? body, string error)
    {
        await using var page = await OpenAsync();
        page.Answer = _ => status == 0 ? null : ExtensionPage.Reply(status, body, level: level);

        await PasteAsync(page, _text);

        await Expect(page.Page.GetByText(error)).ToBeVisibleAsync();
        await Expect(page.Page.GetByRole(AriaRole.Button, new() { Name = "Connect" })).ToBeEnabledAsync();
        Assert.Null(await page.StoredCodeAsync());
        Assert.Equal([ExtensionPage.Pattern], await page.AskedAsync("removed"));
    }

    // Its permission had been taken away. The old code removes its own row, so that no dead row stays.
    [Fact]
    public async Task Connecting_again_to_the_same_address_removes_the_earlier_code_there()
    {
        await using var page = await OpenAsync(ExtensionPage.Code, permitted: false);
        page.Answer = r => r.Method == "POST" ? ExtensionPage.Reply(200, _exchange) : ExtensionPage.Reply(204);
        const string fresh = "tks_AFreshTextFromTheSettingsPage01234567890123";

        await PasteAsync(page, ExtensionPage.Address + "/#" + fresh);

        await Expect(Connected(page)).ToBeVisibleAsync();
        await Poll(() => Task.FromResult(page.Requests.Count == 2));
        Assert.Equal(["POST", "DELETE"], page.Requests.Select(r => r.Method));
        Assert.Equal(ExtensionPage.Address + "/api/saves/connection", page.Requests[1].Url);
        Assert.Equal("Bearer " + ExtensionPage.Code, (await page.Requests[1].AllHeadersAsync())["authorization"]);
        Assert.Equal(_new, await page.StoredCodeAsync());
    }

    [Fact]
    public async Task A_code_never_goes_to_another_address_than_its_own()
    {
        await using var page = await OpenAsync(ExtensionPage.Code, permitted: false);
        page.Answer = _ => ExtensionPage.Reply(200, _exchange);
        const string fresh = "tks_AFreshTextFromAnotherTokama0123456789012345";

        await PasteAsync(page, "https://other.example/#" + fresh);

        await Expect(Connected(page)).ToBeVisibleAsync();
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var request = Assert.Single(page.Requests);
        Assert.Equal("https://other.example/api/saves/connection", request.Url);
        Assert.Equal("Bearer " + fresh, (await request.AllHeadersAsync())["authorization"]);
    }

    // The permission it needs is the one just asked for.
    [Fact]
    public async Task A_failed_exchange_leaves_the_permission_of_the_stored_address()
    {
        await using var page = await OpenAsync(ExtensionPage.Code, permitted: false);
        page.Answer = _ => ExtensionPage.Reply(401);

        await PasteAsync(page, _text);

        await Expect(page.Page.GetByText(_refused)).ToBeVisibleAsync();
        Assert.Empty(await page.AskedAsync("removed"));
        Assert.Equal(ExtensionPage.Code, await page.StoredCodeAsync());
    }

    [Theory]
    [InlineData(204, "1", true)]
    [InlineData(401, "1", false)]
    [InlineData(401, null, true)]
    [InlineData(404, "1", true)]
    [InlineData(500, "1", true)]
    [InlineData(0, null, true)]
    public async Task Opening_the_options_forgets_a_connection_only_when_Tokama_refuses_it(int status, string? level, bool kept)
    {
        await using var page = await OpenAsync(ExtensionPage.Code);
        page.Answer = _ => status == 0 ? null : ExtensionPage.Reply(status, level: level);
        await page.Page.ReloadAsync();

        await Poll(() => Task.FromResult(page.Requests.Count >= 1));
        await Expect(page.Page.GetByText("This browser is no longer connected")).ToBeVisibleAsync(new() { Visible = !kept });
        await Expect(Connected(page)).ToBeVisibleAsync(new() { Visible = kept });
        await Expect(Field(page)).ToBeVisibleAsync(new() { Visible = !kept });
        Assert.Equal(kept ? ExtensionPage.Code : null, await page.StoredCodeAsync());
        Assert.Equal(kept ? [] : [ExtensionPage.Pattern], await page.AskedAsync("removed"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ExtensionPage.Code)]
    public async Task Without_a_usable_connection_the_options_show_the_form_and_send_nothing(string? code)
    {
        await using var page = await OpenAsync(code, permitted: false);

        await Expect(Field(page)).ToBeVisibleAsync();
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Empty(page.Requests);
    }

    [Fact]
    public async Task A_late_refusal_leaves_a_connection_made_since()
    {
        await using var page = await OpenAsync(ExtensionPage.Code);
        // The page's own first question is over, so that it can't be counted below.
        await Poll(() => Task.FromResult(page.Requests.Count == 1));
        page.Answer = _ => ExtensionPage.Reply(401);
        var held = new TaskCompletionSource();
        page.Hold = held.Task;
        page.Requests.Clear();
        await page.Page.ReloadAsync();
        await Poll(() => Task.FromResult(page.Requests.Count == 1));

        await page.Page.EvaluateAsync("code => { window.stored.code = code; }", _new);
        held.SetResult();
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.Equal(_new, await page.StoredCodeAsync());
        Assert.Empty(await page.AskedAsync("removed"));
    }

    // Opera GX is not checked in that browser: it is assumed to name itself so.
    [Fact]
    public async Task A_brand_that_starts_with_Opera_is_sent_as_Opera()
    {
        await using var page = await OpenAsync(brand: "Opera GX");
        page.Answer = _ => ExtensionPage.Reply(200, _exchange);

        await PasteAsync(page, _text);

        await Expect(Connected(page)).ToBeVisibleAsync();
        Assert.Equal("""{"browser":"Opera","system":"macOS"}""", Assert.Single(page.Requests).PostData);
    }

    private static async Task Poll(Func<Task<bool>> done)
    {
        for (var i = 0; i < 100 && !await done(); i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.True(await done());
    }

    // The options page is where the popup's "Tokama has a new address" leads.
    [Fact]
    public async Task A_Tokama_with_a_new_address_is_connected_after_a_disconnect()
    {
        const string moved = "http://moved.example:9000";
        const string fresh = "tks_AFreshTextFromTheSettingsPage01234567890123";
        await using var options = await ExtensionPage.OpenAsync(browser, "options.html");
        options.Answer = request => request.Url.StartsWith(moved, StringComparison.Ordinal)
            ? ExtensionPage.Reply(200, """{"code":"tks_TheCodeThatTheExchangeAnswersWith0123456789"}""")
            : null;
        await Expect(options.Page.GetByText("Has your Tokama a new address? Press Disconnect, then paste a new connection text here.")).ToBeVisibleAsync();

        await options.Page.GetByRole(AriaRole.Button, new() { Name = "Disconnect" }).ClickAsync();
        await options.Page.GetByLabel("Connection text").FillAsync($"{moved}/#{fresh}");
        options.Requests.Clear();
        await options.Page.GetByRole(AriaRole.Button, new() { Name = "Connect" }).ClickAsync();

        await Expect(options.Page.GetByText("This browser is connected to your Tokama")).ToBeVisibleAsync();
        Assert.Equal(moved, await options.Page.EvaluateAsync<string>("() => window.stored.address"));
        Assert.Equal([moved + "/*"], await options.Page.EvaluateAsync<string[]>("() => window.granted"));
        // One request, to the new address, with the new text's code: the old code stays where it was.
        var request = Assert.Single(options.Requests);
        Assert.Equal(moved + "/api/saves/connection", request.Url);
        Assert.Equal($"Bearer {fresh}", (await request.AllHeadersAsync())["authorization"]);
    }
}
