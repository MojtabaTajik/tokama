using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Tokama.Features.Interests;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>"Try it" through its pages, with the real ranking behind a stubbed provider.</summary>
public sealed class TryPageTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private const string _changed = "## AI\n- [high] canary-tried: how models are measured\n";

    private static DateTimeOffset Now => DigestHarness.Now;

    private static StubStep Picks(params string[] ids) => DigestHarness.Answer(DigestAnswers.Json(
        [.. ids.Select(id => DigestAnswers.Pick(id, "what was tried, what it cost"))]));

    /// <summary>A saved list, a key and a finished quiz; the reader wanted what was picked.</summary>
    private async Task SeedAsync()
    {
        await DigestWorld.CreateAsync(Db);
        await Db.EmptyAsync("schedules");
        await QuizSeed.InsertAsync(Db, picked: 12, leftOut: 30, Now.AddDays(-2));
        await using var context = Db.NewContext();
        await QuizStore.StartAsync(context, 0, Now, Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, a => (bool?)a.Picked), Ct);
    }

    private TokamaWebFactory App(RecordedHttpHandler handler, Dictionary<string, string?>? settings = null) =>
        new(Db.ConnectionString, settings, clockStart: Now, testServices: services =>
            services.ConfigureAll<HttpClientFactoryOptions>(
                o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = handler)));

    private static RecordedHttpHandler Provider(params StubStep[] steps) => new(
        Path.Combine(AppContext.BaseDirectory, "Shared", "Ai", "Providers", "Anthropic", "Fixtures"), steps);

    private static async Task RunAsync(TokamaWebFactory factory)
    {
        var worker = ActivatorUtilities.CreateInstance<TryWorker>(factory.Services);
        var passes = 0;
        while (await worker.RunDueAsync(Ct) > 0)
        {
            Assert.True(++passes < 10);
        }
    }

    private static async Task<IElement> MainAsync(HttpClient client, string path = "/interests")
    {
        var html = await client.GetStringAsync(path, Ct);
        return new HtmlParser().ParseDocument(html).QuerySelector("main")!;
    }

    /// <summary>The words a reader sees: nothing hidden, one space between words.</summary>
    private static string Text(IElement element)
    {
        var copy = (IElement)element.Clone();
        foreach (var hidden in copy.QuerySelectorAll("[hidden]").ToList())
        {
            hidden.Remove();
        }

        return string.Join(' ', copy.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Box(IElement main) => Text(main.QuerySelector(".interests-check")!);

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string handler, params (string, string)[] fields)
    {
        var page = await client.GetStringAsync("/interests/check", Ct);
        return await SignInTestClient.PostFormAsync(client, $"/interests?handler={handler}", page, fields);
    }

    private static Task<HttpResponseMessage> TryAsync(HttpClient client, string text) =>
        PostAsync(client, "Try", ("view", "text"), ("base", "1"), ("text", text));

    /// <summary>A list in the form's own layout, so that the page can draw it as a form.</summary>
    private static string Laid(string about) => InterestsLayout.Write(new InterestsDocument(
        about, "", [new InterestsTab("AI", [new InterestsTopicRow("Models", "high", "how they are measured")])], "", "", ""));

    /// <summary>What a press of "Save" on the page's form would post.</summary>
    private static async Task<HttpResponseMessage> SaveFormAsync(HttpClient client)
    {
        var html = await client.GetStringAsync("/interests", Ct);
        var form = new HtmlParser().ParseDocument(html).QuerySelector("#interests-form")!;
        var fields = form.QuerySelectorAll("input, textarea, select")
            .Where(e => e.GetAttribute("name") is { Length: > 0 } name && name != "__RequestVerificationToken")
            .Select(e => (e.GetAttribute("name")!, e switch
            {
                IHtmlTextAreaElement area => area.Value,
                IHtmlSelectElement select => select.Value!,
                _ => e.GetAttribute("value") ?? "",
            }));
        return await SignInTestClient.PostFormAsync(client, "/interests", html, [.. fields]);
    }

    private static HttpClient Browser(TokamaWebFactory factory)
    {
        var client = factory.CreateSignInClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        return client;
    }

    private static string? To(HttpResponseMessage response) => response.Headers.Location?.OriginalString;

    private async Task<List<InterestTry>> TriesAsync()
    {
        await using var context = Db.NewContext();
        return await context.InterestTries.AsNoTracking().OrderBy(t => t.Id).ToListAsync(Ct);
    }

    private async Task<string> SavedTablesAsync()
    {
        await using var context = Db.NewContext();
        return string.Join(
            ' ',
            await context.Interests.CountAsync(Ct),
            await context.Digests.CountAsync(Ct),
            await context.Picks.CountAsync(Ct),
            await context.PickStates.CountAsync(Ct),
            await context.Schedules.CountAsync(Ct),
            await context.Database.SqlQueryRaw<int>("SELECT count(*) AS \"Value\" FROM notifications").SingleAsync(Ct));
    }

    [Fact]
    public async Task A_try_waits_shows_its_result_over_the_unsaved_list_and_saves_nothing()
    {
        await SeedAsync();
        var provider = Provider(Picks("1"), Picks("1", "2", "3", "4"));
        await using var factory = App(provider);
        using var client = Browser(factory);
        var saved = await SavedTablesAsync();

        var before = await MainAsync(client);
        using var started = await TryAsync(client, _changed);
        Assert.Matches(@"Try it\s+· about \$0\.\d\d", Text(before.QuerySelector(".interests__actions")!));
        Assert.Equal("/interests/try", To(started));

        using var waiting = await client.GetAsync("/interests/try", Ct);
        Assert.Equal("5", waiting.Headers.GetValues("Refresh").Single());
        var page = await waiting.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Trying your changes on the 20 articles", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form id=\"interests-form\"", page, StringComparison.Ordinal);
        using var away = await client.GetAsync("/interests", Ct);
        Assert.Equal("/interests/try", To(away));
        Assert.Empty(provider.Requests);
        Assert.Equal([TryStatus.Queued, TryStatus.Waiting], (await TriesAsync()).Select(t => t.Status));

        await RunAsync(factory);

        using var done = await client.GetAsync("/interests/try", Ct);
        Assert.Equal("/interests", To(done));
        var result = await MainAsync(client);
        Assert.Matches(@"Your saved list: \d+ of 20\. With your changes: \d+ of 20\.", Box(result));
        Assert.Contains("canary-tried", result.QuerySelector("#interests-form")!.OuterHtml, StringComparison.Ordinal);
        Assert.Equal("true", result.QuerySelector("#interests-form")!.GetAttribute("data-unsaved"));
        Assert.Equal("current", result.QuerySelector(".interests-check")!.GetAttribute("data-try"));
        Assert.Equal(saved, await SavedTablesAsync());

        // The same list again is the stored result: no call, no new row.
        using var again = await TryAsync(client, _changed);
        Assert.Equal("/interests", To(again));
        Assert.Equal((2, 2), (provider.Requests.Count, (await TriesAsync()).Count));
        Assert.DoesNotContain("canary-tried", string.Join('\n', factory.Logs.Lines), StringComparison.Ordinal);

        Assert.Contains("<li>Trying changed interests cost ", await client.GetStringAsync("/settings/api-key", Ct), StringComparison.Ordinal);

        using var discarded = await PostAsync(client, "Discard", ("id", $"{(await TriesAsync())[1].Id}"));
        var after = await MainAsync(client);
        Assert.DoesNotContain("canary-tried", after.InnerHtml, StringComparison.Ordinal);
        Assert.Matches(@"^Your saved list agrees with you on \d+ of 20 ", Box(after));
        Assert.Equal(2, (await TriesAsync()).Count);
    }

    [Fact]
    public async Task A_tried_text_without_a_last_line_end_keeps_its_result_when_the_form_saves_it()
    {
        await SeedAsync();
        var provider = Provider(Picks("1"), Picks("1", "2", "3", "4"), Picks("2"));
        await using var factory = App(provider);
        using var client = Browser(factory);
        using var started = await TryAsync(client, Laid("canary-tried").TrimEnd('\n'));
        await RunAsync(factory);
        var tried = Regex.Match(Box(await MainAsync(client)), @"With your changes: (\d+) of 20").Groups[1].Value;

        using var save = await SaveFormAsync(client);
        var after = await MainAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        Assert.StartsWith($"Your saved list agrees with you on {tried} of 20 ", Box(after), StringComparison.Ordinal);
        Assert.Contains("canary-tried", after.QuerySelector("#interests-form")!.OuterHtml, StringComparison.Ordinal);

        // The saved list has run: the next try makes one call, not two.
        using var next = await PostAsync(client, "Try", ("view", "text"), ("base", "2"), ("text", Laid("another")));
        await RunAsync(factory);
        Assert.Equal(3, provider.Requests.Count);
    }

    [Fact]
    public async Task Saving_the_tried_text_while_it_runs_leaves_the_saved_lists_page()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1"), Picks("1", "2", "3", "4")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        using var save = await PostAsync(client, "", ("view", "text"), ("base", "1"), ("text", _changed));

        await RunAsync(factory);
        var main = await MainAsync(client);
        var later = await MainAsync(client);

        Assert.StartsWith("Your saved list agrees with you on ", Box(main), StringComparison.Ordinal);
        Assert.Contains("Saved. Tokama read", Text(main), StringComparison.Ordinal);
        Assert.DoesNotContain("Discard changes", Text(main), StringComparison.Ordinal);
        // Said once: by the "Saved" notice while it shows, else by the box.
        Assert.DoesNotContain("Your next digest uses this list", Box(main), StringComparison.Ordinal);
        Assert.Contains("Your next digest uses this list", Box(later), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tried_text_that_was_saved_does_not_come_back_after_a_later_save()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1"), Picks("1", "2")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        using var tried = await PostAsync(client, "", ("view", "text"), ("base", "1"), ("text", _changed));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        using var later = await PostAsync(
            client, "", ("view", "text"), ("base", "2"), ("text", "## AI\n- [low] canary-later\n"));
        await RunAsync(factory);

        var form = (await MainAsync(client)).QuerySelector("#interests-form")!.OuterHtml;

        Assert.Contains("canary-later", form, StringComparison.Ordinal);
        Assert.DoesNotContain("canary-tried", form, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_another_text_while_a_try_runs_shows_the_try_without_saying_saved()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1"), Picks("1", "2")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        using var save = await PostAsync(
            client, "", ("view", "text"), ("base", "1"), ("text", "## AI\n- [low] saved meanwhile\n"));

        await RunAsync(factory);
        var main = await MainAsync(client);

        Assert.DoesNotContain("Saved. Tokama read", Text(main), StringComparison.Ordinal);
        Assert.Contains("Your saved list changed after this try, so these numbers", Box(main), StringComparison.Ordinal);
        Assert.DoesNotContain("You changed your interests after this try", Box(main), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_try_can_be_discarded_and_promises_nothing_about_the_next_digest()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1"), DigestHarness.Answer("No list here.")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        await RunAsync(factory);

        var failed = await MainAsync(client);
        using var discarded = await PostAsync(client, "Discard", ("id", failed.QuerySelector("form[data-discard] [name=id]")!.GetAttribute("value")!));
        var after = await MainAsync(client);

        Assert.EndsWith("Nothing is saved. Press Try it again, or discard your changes. Discard changes", Box(failed), StringComparison.Ordinal);
        Assert.Contains("On these 20 articles it still ", Box(failed), StringComparison.Ordinal);
        Assert.DoesNotContain("Your next digest uses this list", Box(failed), StringComparison.Ordinal);
        Assert.Contains("Your next digest uses this list", Box(after), StringComparison.Ordinal);
        Assert.DoesNotContain("canary-tried", after.InnerHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_notice_goes_when_the_key_works_again_and_the_way_out_stays()
    {
        await SeedAsync();
        await using var factory = App(Provider(StubStep.Respond("error-invalid-key")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        await RunAsync(factory);

        var refused = Box(await MainAsync(client));
        await using (var context = Db.NewContext())
        {
            await context.ApiKeys.ExecuteUpdateAsync(
                s => s.SetProperty(k => k.Status, ApiKeyStatus.Valid)
                    .SetProperty(k => k.InvalidReason, (ApiKeyInvalidReason?)null),
                Ct);
        }

        var replaced = Box(await MainAsync(client));

        Assert.Contains("Trying needs a working API key.", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("API key", replaced, StringComparison.Ordinal);
        Assert.Contains("discard your changes", replaced, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_hint_starts_at_the_third_paid_try_and_a_stored_result_shows_none()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1"), Picks("1"), Picks("1"), Picks("1"), Picks("1")));
        using var client = Browser(factory);
        var shown = new List<string>();
        foreach (var list in new[] { "first", "second", "third", "fourth", "third" })
        {
            using var started = await TryAsync(client, _changed + list + "\n");
            await RunAsync(factory);
            shown.Add(Box(await MainAsync(client)));
        }

        Assert.All(shown, box => Assert.Contains("With your changes", box, StringComparison.Ordinal));
        Assert.DoesNotContain("on these 20 articles. A list tuned", shown[1], StringComparison.Ordinal);
        Assert.Contains("That was your third try on these 20 articles. A list tuned", shown[2], StringComparison.Ordinal);
        Assert.Contains("You have tried 4 times on these 20 articles. A list tuned", shown[3], StringComparison.Ordinal);
        Assert.DoesNotContain("A list tuned", shown[4], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_save_from_elsewhere_dates_the_result_and_the_next_save_asks_first()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        await RunAsync(factory);
        await using (var context = Db.NewContext())
        {
            context.Interests.Add(new Interest { Text = "- [high] Saved elsewhere\n", SavedAt = Now });
            await context.SaveChangesAsync(Ct);
        }

        var main = await MainAsync(client);
        using var save = await PostAsync(client, "", ("view", "text"), ("base", "1"), ("text", _changed));

        Assert.Contains("Out of date", Box(main), StringComparison.Ordinal);
        Assert.NotEqual("current", main.QuerySelector(".interests-check")!.GetAttribute("data-try"));
        Assert.Contains("This list changed while you had it open.", await save.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Null((await TriesAsync())[1].ClosedAt);

        using var replaced = await PostAsync(client, "", ("view", "text"), ("base", "2"), ("text", _changed));
        Assert.NotNull((await TriesAsync())[1].ClosedAt);
    }

    [Fact]
    public async Task A_failed_try_gives_the_list_back_with_the_reason()
    {
        await SeedAsync();
        await using var factory = App(Provider(DigestHarness.Answer("No list here.")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        await RunAsync(factory);

        var main = await MainAsync(client);

        Assert.Contains("The try didn’t run. The answer didn’t pass Tokama’s checks", Box(main), StringComparison.Ordinal);
        Assert.Contains("Tokama agreed with you on 20 of 20", Box(main).Replace("all 20", "20 of 20", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("canary-tried", main.QuerySelector("#interests-form")!.OuterHtml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("limit", "No more tries for now.")]
    [InlineData("no key", "Trying needs a working API key.")]
    [InlineData("nothing", "Nothing to try yet: the form holds your saved list.")]
    [InlineData("nothing, no last line end", "Nothing to try yet: the form holds your saved list.")]
    [InlineData("list", "Not tried yet.")]
    public async Task A_refused_press_says_why_keeps_the_list_and_writes_nothing(string why, string words)
    {
        await SeedAsync();
        var list = why switch
        {
            "nothing" => DigestAnswers.InterestsText,
            "nothing, no last line end" => DigestAnswers.InterestsText.TrimEnd('\n'),
            "list" => _changed + "- [urgent] canary-tried\n",
            _ => _changed,
        };
        await using (var context = Db.NewContext())
        {
            if (why == "no key")
            {
                await context.ApiKeys.ExecuteDeleteAsync(Ct);
            }
            else if (why == "limit")
            {
                context.InterestTries.AddRange(Enumerable.Range(0, TryStore.TriesPerDay).Select(_ => new InterestTry
                {
                    QuizId = 0,
                    BaselineId = 0,
                    Status = TryStatus.Ok,
                    CreatedAt = Now.AddHours(-1),
                    CalledAt = Now.AddHours(-1),
                    ClosedAt = Now,
                }));
                await context.SaveChangesAsync(Ct);
            }
        }

        var rows = (await TriesAsync()).Count;
        var provider = Provider();
        await using var factory = App(provider);
        using var client = Browser(factory);

        using var response = await TryAsync(client, list);

        var main = new HtmlParser().ParseDocument(await response.Content.ReadAsStringAsync(Ct)).QuerySelector("main")!;
        Assert.Contains(words, Text(main), StringComparison.Ordinal);
        Assert.Contains(list.Trim(), main.QuerySelector("textarea")!.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Discard changes", Text(main), StringComparison.Ordinal);
        Assert.Equal(rows, (await TriesAsync()).Count);
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task A_new_quiz_waits_for_the_run_and_then_takes_the_tries_out_of_sight()
    {
        await SeedAsync();
        await using var factory = App(Provider(Picks("1")));
        using var client = Browser(factory);
        using var started = await TryAsync(client, _changed);
        factory.Clock.Advance(TimeSpan.FromDays(31));
        await QuizSeed.InsertAsync(Db, picked: 10, leftOut: 10, factory.Clock.GetUtcNow().AddDays(-1), kind: "new ");
        await using var context = Db.NewContext();
        await QuizStore.StartAsync(context, 1, factory.Clock.GetUtcNow(), Ct);
        Assert.Equal(1, await context.Quizzes.Select(q => q.Id).SingleAsync(Ct));

        await RunAsync(factory);
        await context.InterestTries.ExecuteUpdateAsync(
            s => s.SetProperty(t => t.CreatedAt, factory.Clock.GetUtcNow().AddDays(-1)), Ct);
        await QuizStore.StartAsync(context, 1, factory.Clock.GetUtcNow(), Ct);

        Assert.Equal(2, await context.Quizzes.Select(q => q.Id).SingleAsync(Ct));
        var tries = await TriesAsync();
        Assert.All(tries, t => Assert.True(t.Text.Length == 0 && t.ClosedAt is not null && t.CostUsd > 0));
        Assert.DoesNotContain("canary-tried", (await MainAsync(client)).InnerHtml, StringComparison.Ordinal);

        // Older than last month: the page that shows what tries cost does not count it any more.
        await context.InterestTries.ExecuteUpdateAsync(
            s => s.SetProperty(t => t.CreatedAt, factory.Clock.GetUtcNow().AddDays(-70)), Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, (bool?)true), Ct);
        factory.Clock.Advance(TimeSpan.FromDays(31));
        await QuizSeed.InsertAsync(Db, picked: 10, leftOut: 10, factory.Clock.GetUtcNow().AddDays(-1), kind: "third ");
        await QuizStore.StartAsync(context, 2, factory.Clock.GetUtcNow(), Ct);
        Assert.Empty(await TriesAsync());
    }

    [Theory]
    [InlineData("the quiz is old")]
    [InlineData("the ranking is off")]
    public async Task Without_a_quiz_or_a_ranking_to_try_on_there_is_no_button_and_a_press_starts_nothing(string why)
    {
        await SeedAsync();
        var off = why == "the ranking is off";
        await using (var context = Db.NewContext())
        {
            await context.QuizArticles.Where(a => a.Position == 1).ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, a => !a.Picked), Ct);
        }

        await using var factory = App(Provider(), off ? new() { ["Digests:Enabled"] = "false" } : null);
        if (!off)
        {
            factory.Clock.Advance(TimeSpan.FromDays(31));
        }

        using var client = Browser(factory);

        var main = await MainAsync(client);
        using var response = await TryAsync(client, _changed);

        Assert.DoesNotContain("Try it", Text(main), StringComparison.Ordinal);
        Assert.Contains(
            off ? "Change your interests below so the next digests fit better" : "Its articles are too old to try changes on",
            Box(main),
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await TriesAsync());
    }

    [Theory]
    [InlineData("Try")]
    [InlineData("Discard")]
    public async Task A_press_without_a_session_or_a_token_changes_nothing(string handler)
    {
        await SeedAsync();
        await using var factory = App(Provider());
        using var signedIn = Browser(factory);
        using var stranger = factory.CreateSignInClient();
        using var content = new FormUrlEncodedContent([new("view", "text"), new("base", "1"), new("text", _changed)]);

        using var unsigned = await stranger.PostAsync($"/interests?handler={handler}", content, Ct);
        using var forged = await signedIn.PostAsync(
            $"/interests?handler={handler}",
            new FormUrlEncodedContent([new("view", "text"), new("base", "1"), new("text", _changed)]), Ct);

        Assert.NotEqual(HttpStatusCode.OK, unsigned.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Empty(await TriesAsync());
    }
}
