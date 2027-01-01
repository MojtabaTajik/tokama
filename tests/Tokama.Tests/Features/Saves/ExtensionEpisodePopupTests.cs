using System.Text.Json;
using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Saves;

/// <summary>The popup on a page with sound, and what it says about the episode being saved.</summary>
public sealed class ExtensionEpisodePopupTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string _sound = "https://sound.example/episodes/easy-miles.mp3";

    private static readonly object _easyMiles = new { sound = _sound, title = "<img src=x onerror=alert(1)>", seconds = 3100, playing = true };

    private static readonly object _other = new { sound = "https://sound.example/episodes/hills.mp3", title = "Hills", seconds = 0, playing = false };

    private static object Page(params object[] sounds) =>
        new { url = "https://show.example/p/easy-miles", sounds, more = false, feeds = new[] { "https://show.example/feed.xml" } };

    private Task<ExtensionPage> OpenAsync(object? tab = null) =>
        ExtensionPage.OpenAsync(browser, "popup.html", tab: tab ?? Page(_easyMiles));

    private static ILocator Box(ExtensionPage popup) => popup.Page.Locator("#job");

    private static ILocator View(ExtensionPage popup) => popup.Page.Locator("#view");

    private static System.Text.Json.Nodes.JsonObject Job(string state, object? more = null)
    {
        var job = JsonSerializer.SerializeToNode(new
        {
            id = "one",
            state,
            episode = new { url = "https://show.example/p/easy-miles", sound = _sound, title = "Easy miles", seconds = 3100, feeds = Array.Empty<string>() },
        })!.AsObject();
        foreach (var (name, value) in JsonSerializer.SerializeToNode(more ?? new { })!.AsObject())
        {
            job[name] = value?.DeepClone();
        }

        return job;
    }

    [Fact]
    public async Task A_page_with_one_sound_names_it_and_nothing_is_sent_before_the_press()
    {
        await using var popup = await OpenAsync();

        await Expect(View(popup)).ToContainTextAsync("<img src=x onerror=alert(1)>");
        await Expect(View(popup)).ToContainTextAsync("52 min");
        await Expect(popup.Page.Locator("img")).ToHaveCountAsync(0);
        await Expect(popup.Page.Locator("#sent")).ToHaveTextAsync(
            "Saving sends the address, title and text to Tokama, never the sound. Your next digest summarizes it with AI, on your own API key.");
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save only the page’s text" })).ToBeVisibleAsync();
        Assert.Empty(popup.Requests);
        Assert.Empty(await popup.MessagesAsync());

        await popup.PressAsync("Save this episode");

        await popup.Page.WaitForFunctionAsync("() => window.asked.messages.length === 1");
        var message = Assert.Single(await popup.MessagesAsync());
        Assert.Equal("""
            {"to":"background","cmd":"save","episode":{"url":"https://show.example/p/easy-miles","sound":"https://sound.example/episodes/easy-miles.mp3","title":"<img src=x onerror=alert(1)>","seconds":3100,"feeds":["https://show.example/feed.xml"]}}
            """, message);
        Assert.Empty(popup.Requests);
    }

    [Fact]
    public async Task Several_sounds_are_listed_each_with_its_own_Save()
    {
        await using var popup = await OpenAsync(Page(_easyMiles, _other));

        await Expect(View(popup)).ToContainTextAsync("2 episodes on this page");
        // Each button says for a screen reader which episode it is for.
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save: Hills", Exact = true })).ToBeVisibleAsync();
        await Expect(popup.Page.Locator(".popup__row button")).ToHaveTextAsync(["Save", "Save"]);
        await Expect(popup.Page.Locator(".popup__now")).ToHaveTextAsync("Playing");
        await popup.EpisodesAsync(Job("waiting"));
        await Expect(popup.Page.Locator(".popup__row").First).ToContainTextAsync("52 min");
        await Expect(popup.Page.Locator(".popup__row").First).ToContainTextAsync("Waiting");
        await Expect(popup.Page.Locator(".popup__row button")).ToHaveTextAsync(["Cancel", "Save"]);
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Cancel: <img src=x onerror=alert(1)>" })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task A_page_without_sound_has_the_popup_it_had()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a", title = "An article", text = "words" });

        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" })).ToBeVisibleAsync();
        await popup.Page.WaitForFunctionAsync("() => window.asked.scripts === 2");
        await Expect(popup.Page.GetByRole(AriaRole.Button, new() { Name = "Save this page" })).ToBeVisibleAsync();
        await Expect(Box(popup)).ToBeEmptyAsync();
    }

    public static TheoryData<string, string, string, string> States() => new()
    {
        { "looking", "{}", "Looking for a transcript…", "" },
        { "running", """{"phase":"sound"}""", "Getting ready", "Keep the browser open." },
        { "running", """{"phase":"model","done":14000000,"total":38016698}""", "Getting ready: 14 of 38 MB", "Only the first time. Keep the browser open." },
        { "running", """{"phase":"text","done":750,"total":3100}""", "Transcribing: 12 of 52 min", "You can close this window. Keep the browser open until it is done." },
        { "sending", "{}", "Saving…", "Keep the browser open." },
        { "saved", """{"ready":true}""", "Saved", "The podcast had a transcript ready." },
        { "already", "{}", "Already saved", "This episode is in your Saved list or its archive." },
        { "unsent", """{"why":"unreachable"}""", "Transcribed, but not saved yet", "Tokama couldn’t be reached. The text is kept." },
        { "unsent", """{"why":"limit","limit":30}""", "Transcribed, but not saved yet", "That’s 30 saves today. The text is kept." },
        { "asked", """{"host":"cdn.example"}""", "Not saved", "Chrome didn’t let Tokama read sound from cdn.example." },
        { "failed", """{"reason":"load"}""", "Not saved", "The sound couldn’t be loaded. The site may be down, or it is protected." },
        { "failed", """{"reason":"model"}""", "Not saved", "The listening model couldn’t be fetched." },
        { "failed", """{"reason":"closed"}""", "Not saved", "The browser was closed before it was done." },
        { "failed", """{"reason":"stopped"}""", "Not saved", "Transcribing stopped before it was done." },
        { "failed", """{"reason":"rejected"}""", "Not saved", "Tokama didn’t accept this episode." },
        { "failed", """{"reason":"limit"}""", "Not saved", "Too many requests. You can save again later." },
        { "failed", """{"reason":"limit","limit":30}""", "That’s 30 saves today", "You can save again later." },
        { "failed", """{"reason":"large"}""", "Not saved", "This sound file is larger than 300 MB. That’s too large to save." },
        { "failed", """{"reason":"extension"}""", "Update the extension", "Your Tokama is newer than this extension. Update the extension, then save again." },
        { "unsent", """{"why":"extension"}""", "Transcribed, but not saved yet", "The extension needs an update. The text is kept." },
        { "failed", """{"reason":"long"}""", "Not saved", "This episode is longer than 6 hours. That’s too long to save." },
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task Each_state_of_an_episode_has_its_words(string state, string values, string title, string text)
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });

        await popup.EpisodesAsync(Job(state, JsonSerializer.Deserialize<JsonElement>(values)));

        await Expect(Box(popup).Locator(".notice__title")).ToHaveTextAsync(title);
        await Expect(Box(popup)).ToContainTextAsync("Easy miles");
        await Expect(Box(popup)).ToContainTextAsync(text);
    }

    [Fact]
    public async Task What_waits_is_counted_and_the_running_one_is_shown()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        var waiting = Job("waiting", new { id = "two" });

        await popup.EpisodesAsync(waiting, Job("running", new { phase = "text", done = 60, total = 600 }));

        await Expect(Box(popup)).ToContainTextAsync("Transcribing: 1 of 10 min");
        await Expect(Box(popup)).ToContainTextAsync("1 more is waiting. Keep the browser open until they are done.");
    }

    [Fact]
    public async Task Progress_moves_without_replacing_what_can_be_pressed_or_scrolled()
    {
        var many = Enumerable.Range(1, 12)
            .Select(i => (object)new { sound = $"https://sound.example/{i}.mp3", title = $"Episode {i}", seconds = 600 })
            .Append(_easyMiles).ToArray();
        await using var popup = await OpenAsync(Page(many));
        await popup.EpisodesAsync(Job("running", new { phase = "text", done = 60, total = 3100 }));
        await Expect(Box(popup)).ToContainTextAsync("Transcribing: 1 of 52 min");
        await popup.Page.EvaluateAsync(
            "() => { window.cancel = document.querySelector('#job button'); document.querySelector('.popup__list').scrollTop = 100; }");

        await popup.EpisodesAsync(Job("running", new { phase = "text", done = 750, total = 3100 }));

        await Expect(Box(popup)).ToContainTextAsync("Transcribing: 12 of 52 min");
        Assert.True(await popup.Page.EvaluateAsync<bool>("() => window.cancel === document.querySelector('#job button')"));
        Assert.Equal(100, await popup.Page.EvaluateAsync<int>("() => document.querySelector('.popup__list').scrollTop"));
        Assert.Equal(750d / 3100, await popup.Page.EvaluateAsync<double>("() => document.querySelector('#job progress').value"), 6);
    }

    [Theory]
    [InlineData("saved", "Saved")]
    [InlineData("waiting", "Waiting")]
    [InlineData("unsent", "Not saved yet")]
    public async Task The_one_sound_of_a_page_keeps_its_name_when_the_box_shows_something_else(string state, string word)
    {
        await using var popup = await OpenAsync();
        var other = Job("running", new { id = "two", phase = "text", done = 60, total = 600 });
        other["episode"]!["sound"] = "https://sound.example/another.mp3";
        other["episode"]!["title"] = "Another one";

        // Seen before, so that the box does not show it.
        await popup.EpisodesAsync(Job(state, new { seen = true, why = "unreachable" }), other);

        await Expect(Box(popup)).ToContainTextAsync("Another one");
        await Expect(View(popup)).ToContainTextAsync("<img src=x onerror=alert(1)>");
        await Expect(View(popup)).ToContainTextAsync(word);
    }

    [Fact]
    public async Task Nothing_says_that_Chrome_refused_while_its_question_is_open()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        await popup.Page.EvaluateAsync("() => { window.ask = new Promise((answer) => { window.answer = answer; }); }");
        await popup.EpisodesAsync(Job("ask", new { host = "sound.example" }));
        await popup.PressAsync("Continue");

        await popup.EpisodesAsync(Job("asked", new { host = "sound.example" }));

        await Expect(Box(popup)).ToContainTextAsync("Chrome will ask if Tokama may read sound");
        await popup.Page.EvaluateAsync("() => window.answer(false)");
        await Expect(Box(popup)).ToContainTextAsync("Chrome didn’t let Tokama read sound from sound.example.");
    }

    // Every box that stays can be closed.
    [Fact]
    public async Task A_refused_permission_can_be_let_go()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        await popup.EpisodesAsync(Job("asked", new { host = "sound.example", seen = true }));

        await popup.PressAsync("Cancel");

        await popup.Page.WaitForFunctionAsync("() => window.asked.messages.some((m) => m.cmd === 'cancel')");
        Assert.Equal("""{"to":"background","cmd":"cancel","id":"one"}""", Assert.Single(await popup.MessagesAsync()));
    }

    // Tokama may keep refusing a text: the reader can let it go.
    [Fact]
    public async Task A_text_that_was_not_saved_can_be_discarded()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        await popup.EpisodesAsync(Job("unsent", new { why = "rejected", seen = true }));

        await popup.PressAsync("Discard");

        await popup.Page.WaitForFunctionAsync("() => window.asked.messages.some((m) => m.cmd === 'cancel')");
        Assert.Equal("""{"to":"background","cmd":"cancel","id":"one"}""", Assert.Single(await popup.MessagesAsync()));
    }

    // Chrome gives a popup 600px at most.
    [Fact]
    public async Task A_long_list_under_a_progress_box_stays_within_Chromes_height()
    {
        var many = Enumerable.Range(1, 12)
            .Select(i => (object)new { sound = $"https://sound.example/{i}.mp3", title = $"Episode {i}, about a long name that wraps in the list", seconds = 600 })
            .ToArray();
        await using var popup = await OpenAsync(Page(many));
        await popup.Page.SetViewportSizeAsync(360, 600);
        await Expect(popup.Page.Locator(".popup__row")).ToHaveCountAsync(12);
        var job = Job("running", new { phase = "text", done = 60, total = 3100 });
        job["episode"]!["title"] = string.Join(' ', Enumerable.Repeat("A very long name of an episode", 8));

        await popup.EpisodesAsync(job);

        await Expect(Box(popup)).ToContainTextAsync("Transcribing");
        Assert.InRange(await popup.Page.EvaluateAsync<int>("() => document.querySelector('.popup').offsetHeight"), 1, 600);
    }

    // Only the episode's name may be cut short: what the box says stays whole, also with large text.
    [Theory]
    [InlineData("running", """{"phase":"text","done":60,"total":3100}""")]
    [InlineData("failed", """{"reason":"long"}""")]
    [InlineData("failed", """{"reason":"load"}""")]
    public async Task At_twice_the_text_size_nothing_the_box_says_is_cut(string state, string values)
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        await popup.Page.AddStyleTagAsync(new() { Content = "html { font-size: 200%; }" });

        await popup.EpisodesAsync(Job(state, JsonSerializer.Deserialize<JsonElement>(values)));

        var text = Box(popup).Locator(".notice__text");
        await Expect(text).ToBeVisibleAsync();
        Assert.True(await text.EvaluateAsync<bool>("p => p.scrollHeight <= p.clientHeight + 1"));
    }

    // As the app writes them: 52 min, 1 h, 1 h 22 min.
    [Theory]
    [InlineData(3100, "52 min")]
    [InlineData(3600, "1 h")]
    [InlineData(4920, "1 h 22 min")]
    public async Task A_length_reads_as_in_the_app(int seconds, string words)
    {
        await using var popup = await OpenAsync(Page(new { sound = _sound, title = "Easy miles", seconds }));

        await Expect(View(popup).Locator(".popup__meta")).ToHaveTextAsync(words);
        await popup.EpisodesAsync(Job("running", new { phase = "text", done = 750, total = seconds }));
        await Expect(Box(popup).Locator(".notice__title"))
            .ToHaveTextAsync(seconds < 3600 ? "Transcribing: 12 of 52 min" : $"Transcribing: 12 min of {words}");
    }

    // Chrome asks only while the click still counts.
    [Fact]
    public async Task Continue_asks_Chrome_for_the_one_site_within_the_click()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        await popup.EpisodesAsync(Job("ask", new { host = "sound.example" }));
        await Expect(Box(popup)).ToContainTextAsync("Chrome will ask if Tokama may read sound from sound.example. Choose “Allow”.");
        Assert.Empty(await popup.AskedAsync("requested"));
        await Expect(View(popup)).ToBeHiddenAsync();

        await popup.PressAsync("Continue");

        await popup.Page.WaitForFunctionAsync("() => window.asked.messages.length === 2");
        Assert.Equal(["https://sound.example:443/*"], await popup.AskedAsync("requested"));
        Assert.True(await popup.Page.EvaluateAsync<bool>("() => window.asked.inEvent"));
        // The question was shown, so the icon's sign for it goes.
        Assert.Equal(
            ["""{"to":"background","cmd":"seen","ids":["one"]}""", """{"to":"background","cmd":"asked","id":"one"}"""],
            await popup.MessagesAsync());
    }

    [Fact]
    public async Task What_ended_is_marked_as_seen_and_Undo_removes_it()
    {
        await using var popup = await OpenAsync(new { url = "https://example.org/a" });
        popup.Answer = _ => ExtensionPage.Reply(204);
        await popup.EpisodesAsync(Job("saved", new { savedId = 12, savedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
        await popup.Page.WaitForFunctionAsync("() => window.asked.messages.length === 1");
        Assert.Equal("""{"to":"background","cmd":"seen","ids":["one"]}""", Assert.Single(await popup.MessagesAsync()));

        await popup.PressAsync("Undo");

        await Expect(View(popup)).ToContainTextAsync("This episode isn’t saved.");
        var request = Assert.Single(popup.Requests);
        Assert.Equal(("DELETE", ExtensionPage.Address + "/api/saves/12"), (request.Method, request.Url));
    }
}
