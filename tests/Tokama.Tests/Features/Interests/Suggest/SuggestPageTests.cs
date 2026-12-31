using System.Net;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Tokama.Features.Interests;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Features.Interests.PickQuiz;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Interests.Suggest;

/// <summary>"Suggest changes" through its pages, with the real call behind a stubbed provider.</summary>
public sealed class SuggestPageTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private static readonly string _list = InterestsLayout.Write(new(
        "I run.", "",
        [new("Running", [new("Marathon training", "med", "plans")]), new("Home", [new("Heat pumps", "med", "bills")])],
        "", "", ""));

    private static DateTimeOffset Now => DigestHarness.Now;

    private DigestWorld? _world;

    /// <summary>A saved list, a key and a finished quiz; the reader wanted all of it, so two or more were missed.</summary>
    private async Task SeedAsync()
    {
        var world = _world = await DigestWorld.CreateAsync(Db);
        await Db.EmptyAsync("schedules");
        await world.InterestsAsync(_list, Now.AddHours(-3));
        await QuizSeed.InsertAsync(Db, picked: 12, leftOut: 30, Now.AddDays(-2));
        await using var context = Db.NewContext();
        await QuizStore.StartAsync(context, 0, Now, Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, (bool?)true), Ct);
    }

    /// <summary>A raise, a new topic with a description, and new words for one.</summary>
    private async Task<StubStep> ThreeAsync()
    {
        await using var context = Db.NewContext();
        var missed = await context.QuizArticles.Where(a => !a.Picked).OrderBy(a => a.Position)
            .Select(a => a.Position.ToString(System.Globalization.CultureInfo.InvariantCulture)).Take(2).ToListAsync(Ct);
        return Answer(
            new { change = "raise", topic = "Marathon training", tab = "", details = "", reason = "It left out two.", articles = missed },
            new { change = "add", topic = "Home batteries", tab = "Home", details = "canary-payback", reason = "No topic covers them.", articles = missed },
            new { change = "describe", topic = "Heat pumps", tab = "", details = "bills, no adverts", reason = "Too broad.", articles = missed });
    }

    private static StubStep Answer(params object[] suggestions) =>
        DigestHarness.Answer(JsonSerializer.Serialize(new { suggestions }));

    private static RecordedHttpHandler Provider(params StubStep[] steps) => new(
        Path.Combine(AppContext.BaseDirectory, "Shared", "Ai", "Providers", "Anthropic", "Fixtures"), steps);

    private TokamaWebFactory App(RecordedHttpHandler handler) =>
        new(Db.ConnectionString, clockStart: Now, testServices: services =>
            services.ConfigureAll<HttpClientFactoryOptions>(
                o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = handler)));

    private static HttpClient Browser(TokamaWebFactory factory)
    {
        var client = factory.CreateSignInClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        return client;
    }

    private static async Task RunAsync(TokamaWebFactory factory) =>
        Assert.Equal(1, await ActivatorUtilities.CreateInstance<SuggestWorker>(factory.Services).RunDueAsync(Ct));

    private static async Task<(string Html, IElement Main)> GetAsync(HttpClient client, string path = "/interests")
    {
        var html = await client.GetStringAsync(path, Ct);
        return (html, new HtmlParser().ParseDocument(html).QuerySelector("main")!);
    }

    private static async Task<(string Html, IElement Main)> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        return (html, new HtmlParser().ParseDocument(html).QuerySelector("main")!);
    }

    private static string Text(IElement? element) => element is null
        ? ""
        : string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Card(IElement main) => Text(main.QuerySelector("#suggest"));

    private static string Value(IElement main, string name) => main.QuerySelector($"[name='{name}']") switch
    {
        IHtmlTextAreaElement area => area.Value,
        IHtmlSelectElement select => select.Value!,
        { } input => input.GetAttribute("value") ?? "",
        null => "",
    };

    /// <summary>Posts the page's form as it is, with these fields changed, as one of its buttons would.</summary>
    private static Task<HttpResponseMessage> PressAsync(
        HttpClient client, (string Html, IElement Main) page, string to, params (string Name, string Value)[] typed)
    {
        var fields = page.Main.QuerySelector("#interests-form")!.QuerySelectorAll("input, textarea, select")
            .Select(e => e.GetAttribute("name"))
            .OfType<string>()
            .Where(name => name != "__RequestVerificationToken")
            .Select(name => (name, typed.FirstOrDefault(t => t.Name == name) is { Name: not null } change
                ? change.Value
                : Value(page.Main, name)));
        return SignInTestClient.PostFormAsync(client, to, page.Html, [.. fields]);
    }

    /// <summary>Presses the button of the card or the box with this text, the <paramref name="nth"/> of them.</summary>
    private static Task<HttpResponseMessage> ButtonAsync(
        HttpClient client, (string Html, IElement Main) page, string text, int nth = 0,
        params (string, string)[] typed)
    {
        var button = page.Main.QuerySelectorAll("button[form='interests-form'][formaction]")
            .Where(b => Text(b).StartsWith(text, StringComparison.Ordinal)).ElementAt(nth);
        return PressAsync(client, page, button.GetAttribute("formaction")!.Split('#')[0], typed);
    }

    private static string? To(HttpResponseMessage response) => response.Headers.Location?.OriginalString;

    private async Task<List<InterestSuggestion>> RowsAsync()
    {
        await using var context = Db.NewContext();
        return await context.InterestSuggestions.AsNoTracking().OrderBy(s => s.Id).ToListAsync(Ct);
    }

    private async Task<int> VersionsAsync()
    {
        await using var context = Db.NewContext();
        return await context.Interests.CountAsync(Ct);
    }

    private const string _about = "tabs[0].topics[0].details";

    [Fact]
    public async Task A_press_waits_and_comes_back_with_the_card_over_the_typed_form()
    {
        await SeedAsync();
        var provider = Provider(await ThreeAsync());
        await using var factory = App(provider);
        using var client = Browser(factory);
        var before = await VersionsAsync();

        var box = await GetAsync(client);
        Assert.Contains("Suggest changes · about $", Text(box.Main), StringComparison.Ordinal);
        Assert.Contains("Or change your interests below yourself", Text(box.Main), StringComparison.Ordinal);
        Assert.DoesNotContain("never sees your answers", box.Html, StringComparison.Ordinal);
        // Enter in a field must still save: a hidden Save comes before the first button that sends the form.
        Assert.Equal("Save", Text(box.Main.QuerySelector("button[type='submit']")!));

        var pressed = await ButtonAsync(client, box, "Suggest changes", typed: (_about, "canary-typed"));
        Assert.Equal((HttpStatusCode.Redirect, "/interests/try"), (pressed.StatusCode, To(pressed)));
        Assert.Contains("Looking for changes in the", Text((await GetAsync(client, "/interests/try")).Main), StringComparison.Ordinal);
        Assert.Empty(provider.Requests);
        using (var waiting = await client.GetAsync("/interests", Ct))
        {
            Assert.Equal("/interests/try", To(waiting));
        }

        await RunAsync(factory);
        var done = await GetAsync(client);

        Assert.StartsWith("3 suggested changes", Card(done.Main), StringComparison.Ordinal);
        Assert.Contains("Marathon training: medium to high", Card(done.Main), StringComparison.Ordinal);
        Assert.Contains("New topic in Home: Home batteries, medium", Card(done.Main), StringComparison.Ordinal);
        Assert.Contains("What you want from it: “canary-payback”", Card(done.Main), StringComparison.Ordinal);
        Assert.Contains("Heat pumps: add “no adverts” to what you want", Card(done.Main), StringComparison.Ordinal);
        Assert.Contains("Your own unsaved changes are still in the form.", Card(done.Main), StringComparison.Ordinal);
        Assert.Contains("check my picks again after a few digests", Card(done.Main), StringComparison.Ordinal);
        Assert.DoesNotContain("Suggest changes", Text(done.Main), StringComparison.Ordinal);
        Assert.Contains("articles it got wrong", Text(done.Main.QuerySelector("details")), StringComparison.Ordinal);
        Assert.Equal("canary-typed", Value(done.Main, _about));
        Assert.Equal("true", done.Main.QuerySelector("#interests-form")!.GetAttribute("data-unsaved"));
        Assert.Equal(before, await VersionsAsync());
        Assert.DoesNotContain("canary", string.Join('\n', factory.Logs.Lines), StringComparison.Ordinal);

        var discarded = await SignInTestClient.PostFormAsync(client, "/interests?handler=Discard", done.Html);
        Assert.Equal("/interests", To(discarded));
        var after = await GetAsync(client);
        Assert.Equal("plans", Value(after.Main, _about));
        Assert.StartsWith("3 suggested changes", Card(after.Main), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accept_changes_the_posted_form_and_saves_nothing_then_try_and_save_work()
    {
        await SeedAsync();
        var provider = Provider(
            await ThreeAsync(), DigestHarness.Answer(DigestAnswers.Json()), DigestHarness.Answer(DigestAnswers.Json()));
        await using var factory = App(provider);
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes");
        await RunAsync(factory);
        var before = await VersionsAsync();

        var card = await GetAsync(client);
        var accepted = await ReadAsync(await ButtonAsync(client, card, "Accept", typed: (_about, "my own words")));
        accepted = await ReadAsync(await ButtonAsync(client, accepted, "Accept"));

        Assert.Equal("high", Value(accepted.Main, "tabs[0].topics[0].weight"));
        Assert.Equal("my own words", Value(accepted.Main, _about));
        Assert.Equal("Home batteries", Value(accepted.Main, "tabs[1].topics[1].name"));
        Assert.Equal("bills", Value(accepted.Main, "tabs[1].topics[0].details"));
        Assert.Equal(2, accepted.Main.QuerySelectorAll("#suggest .chip--ok").Length);
        Assert.Contains("2 changes are in the form, not saved yet.", Card(accepted.Main), StringComparison.Ordinal);
        Assert.Equal("true", accepted.Main.QuerySelector("#interests-form")!.GetAttribute("data-unsaved"));
        Assert.Equal(before, await VersionsAsync());

        // Another run's number or a place that is not there: the posted form stays as it was.
        foreach (var query in new[] { "run=999&change=2", "run=1&change=9", "run=1&change=-1" })
        {
            var same = await ReadAsync(await PressAsync(client, accepted, $"/interests?handler=Accept&{query}"));
            Assert.Equal("bills", Value(same.Main, "tabs[1].topics[0].details"));
        }

        var tried = await PressAsync(client, accepted, "/interests?handler=Try");
        Assert.Equal("/interests/try", To(tried));
        Assert.Equal("Trying your changes on the 20 articles…", Text((await GetAsync(client, "/interests/try")).Main.QuerySelector("h2")));
        var tries = ActivatorUtilities.CreateInstance<TryWorker>(factory.Services);
        while (await tries.RunDueAsync(Ct) > 0)
        {
        }

        var result = await GetAsync(client);
        Assert.Contains("These changes come from the same 20 articles, so this result looks better than it is.", Text(result.Main), StringComparison.Ordinal);
        Assert.DoesNotContain("so a try on them will look better", Text(result.Main), StringComparison.Ordinal);
        Assert.Equal("my own words", Value(result.Main, _about));
        Assert.StartsWith("3 suggested changes", Card(result.Main), StringComparison.Ordinal);

        Assert.Equal("/interests", To(await PressAsync(client, result, "/interests")));
        Assert.Equal(before + 1, await VersionsAsync());
        var saved = await GetAsync(client);
        // Another list is saved now, so the suggestions for the one before are gone.
        Assert.Equal("", Card(saved.Main));
        Assert.Equal("high", Value(saved.Main, "tabs[0].topics[0].weight"));

        // The old tab's Accept changes nothing either.
        var old = await ReadAsync(await ButtonAsync(client, card, "Accept"));
        Assert.Equal("med", Value(old.Main, "tabs[0].topics[0].weight"));
    }

    [Fact]
    public async Task Discarding_a_try_after_a_request_shows_the_saved_list_not_the_older_typed_one()
    {
        await SeedAsync();
        var provider = Provider(
            await ThreeAsync(), DigestHarness.Answer(DigestAnswers.Json()), DigestHarness.Answer(DigestAnswers.Json()));
        await using var factory = App(provider);
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes", typed: (_about, "older words"));
        await RunAsync(factory);

        await PressAsync(client, await GetAsync(client), "/interests?handler=Try", (_about, "newer words"));
        var tries = ActivatorUtilities.CreateInstance<TryWorker>(factory.Services);
        while (await tries.RunDueAsync(Ct) > 0)
        {
        }

        var result = await GetAsync(client);
        Assert.Equal("newer words", Value(result.Main, _about));
        await SignInTestClient.PostFormAsync(
            client, "/interests?handler=Discard", result.Html,
            ("id", result.Main.QuerySelector("[data-discard] input[name='id']")!.GetAttribute("value")!));

        Assert.Equal("plans", Value((await GetAsync(client)).Main, _about));
    }

    [Fact]
    public async Task A_request_after_a_try_brings_back_the_form_of_the_request()
    {
        await SeedAsync();
        var provider = Provider(
            DigestHarness.Answer(DigestAnswers.Json()), DigestHarness.Answer(DigestAnswers.Json()), await ThreeAsync());
        await using var factory = App(provider);
        using var client = Browser(factory);
        await PressAsync(client, await GetAsync(client), "/interests?handler=Try", (_about, "tried words"));
        var tries = ActivatorUtilities.CreateInstance<TryWorker>(factory.Services);
        while (await tries.RunDueAsync(Ct) > 0)
        {
        }

        var pressed = await PressAsync(client, await GetAsync(client), "/interests?handler=Suggest", (_about, "later words"));
        Assert.Equal("/interests/try", To(pressed));
        await RunAsync(factory);

        Assert.Equal("later words", Value((await GetAsync(client)).Main, _about));
    }

    [Fact]
    public async Task One_wrong_article_is_spoken_of_as_one()
    {
        await SeedAsync();
        await using (var context = Db.NewContext())
        {
            await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, a => (bool?)a.Picked), Ct);
            var first = await context.QuizArticles.MinAsync(a => a.Position, Ct);
            await context.QuizArticles.Where(a => a.Position == first)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, a => (bool?)!a.Picked), Ct);
        }

        await using var factory = App(Provider(Answer()));
        using var client = Browser(factory);
        var offered = await GetAsync(client);
        await ButtonAsync(client, offered, "Suggest changes");
        var wait = await GetAsync(client, "/interests/try");
        await RunAsync(factory);
        var none = await GetAsync(client);

        Assert.Contains("Tokama looks at this article and suggests changes to your list. You accept or skip each one.", Text(offered.Main), StringComparison.Ordinal);
        Assert.Contains("Looking for changes in the article Tokama got wrong…", Text(wait.Main), StringComparison.Ordinal);
        Assert.Contains("Tokama found no change that fits the article it got wrong. It may be a close call.", Text(none.Main), StringComparison.Ordinal);
        Assert.Contains("The article it got wrong", Text(none.Main), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("canary-typed")]
    [InlineData("plans")]
    public async Task A_try_that_fails_after_a_failed_request_shows_its_own_notice_and_one_way_out(string atTheRequest)
    {
        await SeedAsync();
        // The try gets an error that is not retried: a retry waits on the host's clock, which stands still.
        await using var factory = App(Provider(StubStep.Respond("error-overloaded"), StubStep.Respond("error-bad-request")));
        using var client = Browser(factory);
        await PressAsync(client, await GetAsync(client), "/interests?handler=Suggest", (_about, atTheRequest));
        await RunAsync(factory);

        await PressAsync(client, await GetAsync(client), "/interests?handler=Try", (_about, "tried words"));
        var tries = ActivatorUtilities.CreateInstance<TryWorker>(factory.Services);
        while (await tries.RunDueAsync(Ct) > 0)
        {
        }

        var page = await GetAsync(client);

        Assert.Contains("The try didn’t run.", Text(page.Main), StringComparison.Ordinal);
        Assert.DoesNotContain("The suggestions didn’t come.", Text(page.Main), StringComparison.Ordinal);
        Assert.Single(page.Main.QuerySelectorAll("[data-discard]"));
    }

    [Fact]
    public async Task A_text_that_does_not_open_in_the_form_is_said_before_any_call()
    {
        await SeedAsync();
        var handler = Provider();
        await using var factory = App(handler);
        using var client = Browser(factory);

        var page = await ReadAsync(await SignInTestClient.PostFormAsync(
            client, "/interests?handler=Suggest", (await GetAsync(client)).Html,
            [("view", "text"), ("base", "1"), ("text", "## Running\n- [med] Marathon training: plans\n")]));

        Assert.Contains("Your text doesn’t open in the form, so changes can’t be put into it.", Text(page.Main), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_text_broken_while_the_request_ran_gets_the_true_reason_once()
    {
        await SeedAsync();
        await using var factory = App(Provider(await ThreeAsync()));
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes");
        await RunAsync(factory);

        var page = await ReadAsync(await SignInTestClient.PostFormAsync(
            client, "/interests?handler=Skip&run=1&change=0", (await GetAsync(client)).Html,
            [("view", "text"), ("base", "1"), ("text", "## Running\n- [med] Marathon training: plans\n")]));
        var card = Card(page.Main);

        Assert.Equal(2, card.Split("Your text doesn’t open in the form").Length);
        Assert.DoesNotContain("Changed in the form since", card, StringComparison.Ordinal);
        Assert.DoesNotContain("Accept", card, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_try_is_said_over_an_older_failed_request()
    {
        await SeedAsync();
        await using var factory = App(Provider(StubStep.Respond("error-overloaded")));
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes");
        await RunAsync(factory);

        var refused = await ReadAsync(await PressAsync(client, await GetAsync(client), "/interests?handler=Try"));

        Assert.Contains("Nothing to try yet", Text(refused.Main), StringComparison.Ordinal);
        Assert.DoesNotContain("The suggestions didn’t come.", Text(refused.Main), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_tab_with_other_words_keeps_them_while_the_first_request_runs()
    {
        await SeedAsync();
        await using var factory = App(Provider());
        using var client = Browser(factory);
        var tab = await GetAsync(client);
        await ButtonAsync(client, tab, "Suggest changes");

        var same = await ButtonAsync(client, tab, "Suggest changes");
        var other = await ReadAsync(await ButtonAsync(client, tab, "Suggest changes", typed: (_about, "other words")));

        Assert.Equal("/interests/try", To(same));
        Assert.Contains("Tokama is already looking for changes.", Text(other.Main), StringComparison.Ordinal);
        Assert.Equal("other words", Value(other.Main, _about));
        Assert.Single(await RowsAsync());
    }

    [Theory]
    [InlineData("bills", "bills, no adverts", "Heat pumps: add “no adverts” to what you want")]
    [InlineData("", "no adverts", "Heat pumps: add “no adverts” to what you want")]
    [InlineData("bills", "bills.", "Heat pumps: new words for what you want")]
    [InlineData("pan", "pans", "Heat pumps: new words for what you want")]
    public void New_words_are_named_alone_only_when_they_are_added_at_the_end(string old, string next, string title) =>
        Assert.Equal(title, ChangeWords.Of(new SuggestedChange
        {
            Kind = ChangeKind.Describe,
            Topic = "Heat pumps",
            Details = old,
            NewDetails = next,
        }).Title);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skip_takes_one_change_away_and_a_double_click_only_one(bool asText)
    {
        await SeedAsync();
        await using var factory = App(Provider(await ThreeAsync()));
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes");
        await RunAsync(factory);
        var page = await GetAsync(client);
        if (asText)
        {
            page = await ReadAsync(await PressAsync(client, page, "/interests?handler=AsText"));
        }

        // Too soon after the page was drawn: the second click of the click before.
        page = await ReadAsync(await ButtonAsync(client, page, "Skip"));
        Assert.StartsWith("3 suggested changes", Card(page.Main), StringComparison.Ordinal);

        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        page = await ReadAsync(await ButtonAsync(client, page, "Skip"));

        Assert.StartsWith("2 suggested changes", Card(page.Main), StringComparison.Ordinal);
        Assert.DoesNotContain("Marathon training:", Card(page.Main), StringComparison.Ordinal);
        Assert.Equal(asText, page.Main.QuerySelector("textarea[name='text']") is not null);
        Assert.Contains("Accept all you want before you save.", Card(page.Main), StringComparison.Ordinal);

        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        page = await ReadAsync(await ButtonAsync(client, page, "Skip"));
        // With one left there is no "all".
        Assert.DoesNotContain("Accept all you want", Card(page.Main), StringComparison.Ordinal);

        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        page = await ReadAsync(await ButtonAsync(client, page, "Skip"));

        Assert.StartsWith("No suggestions left", Card(page.Main), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accept_in_the_text_view_changes_only_its_line()
    {
        await SeedAsync();
        await using var factory = App(Provider(await ThreeAsync()));
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes");
        await RunAsync(factory);
        var text = await ReadAsync(await PressAsync(client, await GetAsync(client), "/interests?handler=AsText"));

        var accepted = await ReadAsync(await ButtonAsync(client, text, "Accept"));

        Assert.Equal(
            _list.Replace("[med] Marathon", "[high] Marathon", StringComparison.Ordinal),
            Value(accepted.Main, "text").Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("nothing", "No change to suggest Tokama found no change that fits the")]
    [InlineData("busy", "The suggestions didn’t come. Anthropic was too busy to answer. Nothing is wrong on your side. Press Suggest changes again.")]
    [InlineData("no key", "Suggesting needs a working API key. Tokama has no API key of yours. Add a key in a new tab, then come back and press Suggest changes.")]
    [InlineData("saved since", "so its misses may already be fixed. For suggestions, check my picks again after a few digests.")]
    public async Task The_other_states_say_what_happened(string state, string words)
    {
        await SeedAsync();
        if (state == "saved since")
        {
            await _world!.InterestsAsync(_list, Now.AddMinutes(1));
        }

        var step = state == "nothing" ? Answer() : StubStep.Respond("error-overloaded");
        await using var factory = App(Provider(step, step, step));
        using var client = Browser(factory);
        var page = await GetAsync(client);
        if (state == "no key")
        {
            await using var context = Db.NewContext();
            await context.ApiKeys.ExecuteDeleteAsync(Ct);
            page = await ReadAsync(await ButtonAsync(client, page, "Suggest changes"));
        }
        else if (state != "saved since")
        {
            await ButtonAsync(client, page, "Suggest changes");
            await RunAsync(factory);
            page = await GetAsync(client);
        }

        Assert.Contains(words, Text(page.Main), StringComparison.Ordinal);
        Assert.Equal(state is "busy" or "no key", Text(page.Main).Contains("Suggest changes ·", StringComparison.Ordinal)
            || page.Main.QuerySelector("button[formaction$='Suggest']") is not null);
    }

    [Fact]
    public async Task A_form_that_a_save_would_refuse_starts_nothing()
    {
        await SeedAsync();
        await using var factory = App(Provider());
        using var client = Browser(factory);

        var refused = await ReadAsync(await ButtonAsync(
            client, await GetAsync(client), "Suggest changes", typed: ("tabs[0].topics[0].name", "")));

        Assert.Contains("Nothing suggested yet. Fix the marked field, then press Suggest changes again.", Text(refused.Main), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task The_api_key_page_counts_what_suggestions_cost()
    {
        await SeedAsync();
        await using var factory = App(Provider(await ThreeAsync()));
        using var client = Browser(factory);
        await ButtonAsync(client, await GetAsync(client), "Suggest changes");
        await RunAsync(factory);

        Assert.Contains(
            "<li>Trying and suggesting changes to your interests cost ",
            await client.GetStringAsync("/settings/api-key", Ct),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Suggest")]
    [InlineData("Accept&run=1&change=0")]
    [InlineData("Skip&run=1&change=0")]
    public async Task The_posts_need_the_token(string handler)
    {
        await SeedAsync();
        await using var factory = App(Provider());
        using var client = Browser(factory);
        using var content = new FormUrlEncodedContent([new("view", "form")]);

        var response = await client.PostAsync($"/interests?handler={handler}", content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await RowsAsync());
    }
}
