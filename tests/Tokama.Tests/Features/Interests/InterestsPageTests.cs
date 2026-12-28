using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Interests;
using Tokama.Features.Tags;
using Tokama.Shared.Auth;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Tags;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Interests;

public sealed partial class InterestsPageTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _page = "/interests";
    const string _result = "class=\"interests__result\" tabindex=\"-1\" autofocus";
    private const string _restore = "/interests?handler=Restore";
    private const string _asText = "/interests?handler=AsText";

    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Doc(int n) => $"### Home\n- [high] Topic {n}: x";

    private static HttpClient Client(TokamaWebFactory factory, bool follow = true)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = follow,
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        return client;
    }

    private static async Task<string> GetAsync(HttpClient client) =>
        System.Net.WebUtility.HtmlDecode(await client.GetStringAsync(_page, Ct));

    /// <summary>The starter tags of this test's host.</summary>
    private readonly List<TagEntry> _tags = [];

    private TokamaWebFactory Factory() => new(db.ConnectionString, testServices: TestTags.Catalog(_tags));

    /// <summary>A starter tag with one topic of its own name unless <paramref name="topics"/> says else; chosen or not.</summary>
    private async Task<string> ChooseAsync(string label, string? topics = null, bool chosen = true)
    {
        var key = "t-" + Guid.NewGuid().ToString("N")[..20];
        _tags.Add(TestTags.Tag(key, label, topics ?? $"- [high] {label} news: x"));
        if (chosen)
        {
            await TestTags.ChooseAsync(db, key);
        }

        return key;
    }

    private static async Task<string> AddAsync(HttpClient client, string text, string key)
    {
        var page = await client.GetStringAsync(_page, Ct);
        var token = TokenRegex().Match(page).Groups[1].Value;
        using var body = new FormUrlEncodedContent(
            [new("__RequestVerificationToken", token), new("base", BaseOf(page)), new("text", text), new("key", key)]);
        using var response = await client.PostAsync(_page + "?handler=AddTopics", body, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await BodyAsync(response);
    }

    [Fact]
    public async Task The_list_starts_from_the_chosen_tags_and_nothing_is_stored()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await ChooseAsync("Sea " + suffix);
        await ChooseAsync("Sky " + suffix);
        await using var factory = Factory();
        using var client = Client(factory);

        var html = await GetAsync(client);

        Assert.Contains("This list starts from your tags.", html, StringComparison.Ordinal);
        Assert.Equal(
            InterestsTemplate.For(
                [InterestsLayout.Tab($"Sea {suffix}", $"- [high] Sea {suffix} news: x"),
                    InterestsLayout.Tab($"Sky {suffix}", $"- [high] Sky {suffix} news: x")]),
            Editor(await BodyAsync(await PostAsync(client, null, _asText))));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Adding_a_tags_topics_keeps_the_typed_text_and_saves_nothing()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (sea, sky) = (await ChooseAsync("Sea " + suffix), await ChooseAsync("Sky " + suffix));
        var unchosen = await ChooseAsync("Unchosen " + suffix, chosen: false);
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        Assert.Contains($"Add Sea {suffix}</button>", await GetAsync(client), StringComparison.Ordinal);

        var added = await AddAsync(client, Doc(2) + "\n\n## Skip\nAds.", sea);

        Assert.Equal(
            Doc(2) + $"\n\n### Sea {suffix}\n- [high] Sea {suffix} news: x\n\n## Skip\nAds.", Editor(added));
        Assert.Contains($"Added the starter topics for Sea {suffix}. They aren’t saved yet.", added, StringComparison.Ordinal);
        Assert.Contains("data-unsaved=\"true\"", added, StringComparison.Ordinal);
        Assert.DoesNotContain($"Add Sea {suffix}</button>", added, StringComparison.Ordinal);
        Assert.Contains($"Add Sky {suffix}</button>", added, StringComparison.Ordinal);

        var both = await AddAsync(client, Editor(added), sky);

        Assert.Contains($"### Sea {suffix}\n", Editor(both), StringComparison.Ordinal);
        Assert.Contains($"### Sky {suffix}\n", Editor(both), StringComparison.Ordinal);
        // A tag that is not chosen, and a list with no room left.
        Assert.Equal(Doc(2), Editor(await AddAsync(client, Doc(2), unchosen)));
        var full = Doc(3) + "\n" + new string('a', 20_000 - Doc(3).Length - 1);
        var refused = await AddAsync(client, full, sea);
        Assert.Equal(full, Editor(refused));
        Assert.Contains("The limit is 20,000", refused, StringComparison.Ordinal);
        Assert.Equal(Doc(1), Assert.Single(await RowsAsync()).Text);
    }

    [Fact]
    public async Task A_list_over_the_limit_is_offered_nothing()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var sea = await ChooseAsync("Sea " + suffix);
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        var tooLong = new string('a', 20_001);

        foreach (var html in new[] { await BodyAsync(await PostAsync(client, tooLong)), await AddAsync(client, tooLong, sea) })
        {
            Assert.Contains("Your list is 20,001 characters long.", html, StringComparison.Ordinal);
            Assert.DoesNotContain($"Add Sea {suffix}</button>", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("half a li")]
    public async Task Topics_can_be_added_to_a_list_that_cannot_be_saved_yet(string unfinished)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var sea = await ChooseAsync("Sea " + suffix);
        await using var factory = Factory();
        using var client = Client(factory);

        var added = await AddAsync(client, unfinished, sea);

        Assert.Equal(StarterTopics.Insert(unfinished, $"### Sea {suffix}\n- [high] Sea {suffix} news: x"), Editor(added));
        Assert.Contains($"Added the starter topics for Sea {suffix}.", added, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tag_is_not_offered_when_its_heading_is_there_in_any_case_or_it_has_no_topics()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await ChooseAsync("Sea " + suffix);
        await ChooseAsync("Bare " + suffix, topics: "");
        await ChooseAsync("Sky " + suffix);
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, $"### SEA {suffix.ToUpperInvariant()}\n- [high] Tides: x");

        var html = await GetAsync(client);

        Assert.Contains($"Add Sky {suffix}</button>", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"Add Sea {suffix}</button>", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"Add Bare {suffix}</button>", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Posts as a page that was just loaded does: with <paramref name="text"/> as the text view does, without it with
    /// whatever the page shows.
    /// </summary>
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string? text, string url = _page)
    {
        var page = await client.GetStringAsync(_page, Ct);
        var token = TokenRegex().Match(page).Groups[1].Value;
        Assert.NotEmpty(token);
        List<KeyValuePair<string, string>> form = text is null
            ? FormFields.Of(page)
            : [new("__RequestVerificationToken", token), new("base", BaseOf(page)), new("text", text)];

        return await client.PostAsync(url, new FormUrlEncodedContent(form), Ct);
    }

    private static string BaseOf(string html) => BaseRegex().Match(html).Groups[1].Value;

    /// <summary>Posts from one and the same page: its token, and the given <c>base</c>.</summary>
    private static async Task<string> PostFromAsync(
        HttpClient client, string page, string text, string? baseId = null, string url = _page, bool discard = false, string? asked = null)
    {
        List<KeyValuePair<string, string>> form =
            [new("__RequestVerificationToken", TokenRegex().Match(page).Groups[1].Value), new("base", baseId ?? BaseOf(page)), new("text", text)];
        if (discard)
        {
            form.Add(new("discard", "true"));
        }

        if (asked is not null)
        {
            form.Add(new("asked", asked));
        }

        using var response = await client.PostAsync(url, new FormUrlEncodedContent(form), Ct);
        return await BodyAsync(response);
    }

    [Fact]
    public async Task A_save_from_a_page_that_is_behind_stores_nothing_and_saving_again_replaces()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        var tab = await client.GetStringAsync(_page, Ct); // open before the other save
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, Doc(2));

        var refused = await PostFromAsync(client, tab, Doc(3));

        Assert.Contains("This list changed while you had it open.", refused, StringComparison.Ordinal);
        Assert.Equal(Doc(3), Editor(refused));
        Assert.Contains("data-unsaved=\"true\"", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("Restore previous</button>", refused, StringComparison.Ordinal);
        Assert.Equal([Doc(1), Doc(2)], (await RowsAsync()).Select(r => r.Text));

        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostFromAsync(client, tab, Doc(3), BaseOf(refused));

        Assert.Equal([Doc(1), Doc(2), Doc(3)], (await RowsAsync()).Select(r => r.Text));
        Assert.Equal(Doc(2), Editor(await BodyAsync(await PostAsync(client, null, _restore))));
    }

    [Fact]
    public async Task The_same_text_saved_twice_from_one_page_is_one_version_and_no_conflict()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);

        var first = await PostFromAsync(client, page, Doc(1));
        var second = await PostFromAsync(client, page, Doc(1));

        Assert.Contains("Saved. Tokama read", first, StringComparison.Ordinal);
        Assert.Contains("Saved. Tokama read", second, StringComparison.Ordinal);
        Assert.Single(await RowsAsync());
    }

    /// <summary>A button that only redraws must not move <c>base</c> on: the next save would overwrite without a word.</summary>
    [Fact]
    public async Task Redrawing_the_page_keeps_the_version_it_started_from()
    {
        var sea = await ChooseAsync("Sea " + Guid.NewGuid().ToString("N")[..8]);
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        var tab = await client.GetStringAsync(_page, Ct);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, Doc(2));
        var token = TokenRegex().Match(tab).Groups[1].Value;

        using var added = await client.PostAsync(_page + "?handler=AddTopics", new FormUrlEncodedContent(
            [new("__RequestVerificationToken", token), new("base", BaseOf(tab)), new("text", Doc(1)), new("key", sea)]), Ct);
        var refusedSave = await PostFromAsync(client, tab, "no topics");
        var asked = await PostFromAsync(client, tab, Doc(3), url: _restore);

        Assert.Equal(BaseOf(tab), BaseOf(await BodyAsync(added)));
        Assert.Equal(BaseOf(tab), BaseOf(refusedSave));
        Assert.Equal(BaseOf(tab), BaseOf(asked));
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task Two_saves_at_the_same_moment_store_one_and_report_the_other()
    {
        await using var gate = db.NewContext();
        await using var transaction = await gate.Database.BeginTransactionAsync(Ct);
        await gate.Database.ExecuteSqlAsync($"SELECT 1 FROM account FOR UPDATE", Ct);

        async Task<long?> SaveAsync(int n)
        {
            await using var context = db.NewContext();
            return await InterestVersions.SaveAsync(context, 0, Doc(n), _now.AddMinutes(n), Ct);
        }

        var saves = Task.WhenAll(SaveAsync(1), SaveAsync(2));
        await using (var watch = db.NewContext())
        {
            while (await watch.Database
                .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                .SingleAsync(Ct) < 2)
            {
                Assert.False(saves.IsCompleted, "The saves never waited.");
                await Task.Delay(10, Ct);
            }
        }

        await transaction.CommitAsync(Ct);
        var results = await saves;

        var row = Assert.Single(await RowsAsync());
        Assert.Single(results, r => r is null);
        Assert.Single(results, r => r == row.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("half a li")]
    public async Task Restore_asks_once_before_it_replaces_changes(string typed)
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, Doc(2));
        var page = await client.GetStringAsync(_page, Ct);

        var asked = await PostFromAsync(client, page, typed, url: _restore);

        Assert.Contains("You have changes that aren’t saved.", asked, StringComparison.Ordinal);
        Assert.Equal(typed, Editor(asked));
        Assert.Contains("name=\"discard\" value=\"true\"", asked, StringComparison.Ordinal);
        Assert.Contains("Restore previous</button>", asked, StringComparison.Ordinal);

        // The second click of a double click, and a time that was made up or left out: asked again, nothing replaced.
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var soon = await PostFromAsync(client, asked, typed, url: _restore, discard: true, asked: AskedOf(asked));
        foreach (var answer in new[]
        {
            soon,
            await PostFromAsync(client, asked, typed, url: _restore, discard: true),
            await PostFromAsync(client, asked, typed, url: _restore, discard: true, asked: "-1"),
            await PostFromAsync(client, asked, typed, url: _restore, discard: true, asked: "999999999999999"),
        })
        {
            Assert.Contains("You have changes that aren’t saved.", answer, StringComparison.Ordinal);
            Assert.Equal(typed, Editor(answer));
        }

        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        var restored = await PostFromAsync(client, soon, typed, url: _restore, discard: true, asked: AskedOf(soon));

        Assert.Equal(Doc(1), Editor(restored));
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    private static string AskedOf(string html) =>
        Regex.Match(html, "name=\"asked\" value=\"([0-9]+)\"", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value;

    [Fact]
    public async Task Saving_again_counts_only_after_the_reader_could_read_the_question()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        var tab = await client.GetStringAsync(_page, Ct);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, Doc(2));
        var refused = await PostFromAsync(client, tab, Doc(3));

        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var soon = await PostFromAsync(client, refused, Doc(3), asked: AskedOf(refused));

        Assert.Contains("This list changed while you had it open.", soon, StringComparison.Ordinal);
        Assert.Equal(Doc(3), Editor(soon));
        Assert.Equal(BaseOf(refused), BaseOf(soon));
        Assert.Equal(2, (await RowsAsync()).Count);

        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        await PostFromAsync(client, soon, Doc(3), asked: AskedOf(soon));

        Assert.Equal([Doc(1), Doc(2), Doc(3)], (await RowsAsync()).Select(r => r.Text));
        Assert.Equal(Doc(2), Editor(await BodyAsync(await PostAsync(client, null, _restore))));
    }

    [Fact]
    public async Task A_save_on_the_page_that_asks_about_restore_does_not_wait()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, Doc(2));
        var page = await client.GetStringAsync(_page, Ct);
        var asked = await PostFromAsync(client, page, Doc(3), url: _restore);

        // What the asking page sends for Save, at once.
        await PostFromAsync(client, asked, Doc(3), discard: true, asked: AskedOf(asked));

        Assert.Equal([Doc(1), Doc(2), Doc(3)], (await RowsAsync()).Select(r => r.Text));
    }

    [Fact]
    public async Task The_script_learns_whether_the_reader_is_still_signed_in()
    {
        await using var factory = Factory();
        using var signedIn = Client(factory);
        using var signedOut = factory.CreateClient();

        using var yes = await signedIn.GetAsync(new Uri("/api/interests/session", UriKind.Relative), Ct);
        using var no = await signedOut.GetAsync(new Uri("/api/interests/session", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NoContent, yes.StatusCode);
        Assert.True(yes.Headers.CacheControl!.NoStore);
        Assert.Equal(HttpStatusCode.Unauthorized, no.StatusCode);
    }

    /// <summary>Presses a button of the page: what its form holds, with <paramref name="change"/> typed into it.</summary>
    private static async Task<string> PressAsync(
        HttpClient client, string page, string handler = "", params (string Name, string Value)[] change)
    {
        var fields = FormFields.Of(page);
        foreach (var (name, value) in change)
        {
            fields.RemoveAll(f => f.Key == name);
            fields.Add(new(name, value));
        }

        var url = handler.Length == 0 ? _page : $"{_page}?handler={handler}";
        using var response = await client.PostAsync(url, new FormUrlEncodedContent(fields), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static List<string> Values(string page, string ending) =>
        [.. FormFields.Of(page).Where(f => f.Key.EndsWith(ending, StringComparison.Ordinal)).Select(f => f.Value)];

    [Theory]
    [InlineData("Home energy", 2, "Removed the tab “Home energy” with its 2 topics.")]
    [InlineData("Home energy", 1, "Removed the tab “Home energy” with its 1 topic.")]
    [InlineData("Home energy", 0, "Removed the tab “Home energy”.")]
    [InlineData("", 2, "Removed a tab with its 2 topics.")]
    [InlineData("", 0, "Removed a tab.")]
    public async Task Remove_tab_says_what_it_did(string label, int topics, string sentence)
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);
        factory.Clock.Advance(TimeSpan.FromMinutes(1)); // a press right after the page is drawn removes nothing
        // The first tab of the starter list has two topics. An emptied name is no topic.
        List<(string, string)> edits = [("tabs[0].label", label)];
        edits.AddRange(Enumerable.Range(topics, 2 - topics).SelectMany(i => new[]
        {
            ($"tabs[0].topics[{i}].name", ""), ($"tabs[0].topics[{i}].details", ""),
        }));

        var removed = await PressAsync(client, page, "RemoveTab&tab=1", [.. edits]);

        var html = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(removed);
        var focused = Assert.Single(html.QuerySelectorAll("[autofocus]"));
        Assert.Equal("interests__result", focused.ClassName);
        Assert.Equal(sentence + " Nothing is saved until you press Save.", focused.TextContent.Trim());
        Assert.NotNull(focused.QuerySelector(".notice--warn"));
        Assert.Equal(2, html.QuerySelectorAll(".interests__tab").Length);
        Assert.DoesNotContain(html.QuerySelectorAll("[formaction*=RemoveTab]"), b => b.GetAttribute("formaction")!.Contains('#'));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_form_save_stores_what_the_fields_say_without_the_empty_rows()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);
        var added = await PressAsync(client, page, "AddTopic&tab=1");
        Assert.Equal(1, Regex.Count(added, " autofocus=\"autofocus\""));
        Assert.Matches("id=\"tab-1-topic-3\"[^>]* autofocus=", added);

        var saved = await PressAsync(client, added, "", ("tabs[0].topics[0].name", " Heat pumps "));

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(InterestsTemplate.Text.Replace("Home energy:", "Heat pumps:", StringComparison.Ordinal), row.Text);
        Assert.Contains("Saved. Tokama read 5 topics in 3 tabs", WebUtility.HtmlDecode(saved), StringComparison.Ordinal);

        await PressAsync(client, saved); // unchanged: no new row
        Assert.Single(await RowsAsync());
    }

    [Fact]
    public async Task The_unchanged_starter_list_is_not_saved_from_either_view()
    {
        const string refusal = "This is still the starter list. Change at least one topic to what you care about, then save.";
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);

        var form = WebUtility.HtmlDecode(await PressAsync(client, page, ""));
        var text = WebUtility.HtmlDecode(await BodyAsync(await PostAsync(client, InterestsTemplate.Text)));

        Assert.Contains(refusal, form, StringComparison.Ordinal);
        Assert.Contains("name=\"about\"", form, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(refusal, text, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());

        // With a list of their own, the reader may go back to these words.
        await PostAsync(client, InterestsTemplate.Text.Replace("Bread", "Sourdough", StringComparison.Ordinal));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, InterestsTemplate.Text);
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task The_unchanged_list_from_tags_can_be_saved()
    {
        var label = "Tide " + Guid.NewGuid().ToString("N")[..8];
        await ChooseAsync(label);
        await using var factory = Factory();
        using var client = Client(factory);

        await PressAsync(client, await client.GetStringAsync(_page, Ct), "");

        Assert.Equal(
            InterestsTemplate.For([InterestsLayout.Tab(label, $"- [high] {label} news: x")]),
            Assert.Single(await RowsAsync()).Text);
    }

    [Fact]
    public async Task A_refused_form_save_marks_the_fields_and_stores_nothing()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);

        var refused = await PressAsync(client, page, "",
            ("tabs[0].topics[0].name", "a: b"), ("tabs[1].label", ""), ("stack", "a. b"));
        var html = WebUtility.HtmlDecode(refused);

        Assert.Contains("Fix the 3 marked fields, then save again.", html, StringComparison.Ordinal);
        Assert.Contains("id=\"tab-1-topic-1-error\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"tab-2-error\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"stack-error\"", html, StringComparison.Ordinal);
        Assert.Contains("<details class=\"disclosure\" open", html, StringComparison.Ordinal);
        Assert.Equal("a: b", Values(refused, ".name")[0]);
        Assert.Empty(await RowsAsync());

        var tooLong = await PressAsync(client, page, "", ("about", new string('a', 20_001)));
        Assert.Contains("The limit is 20,000", tooLong, StringComparison.Ordinal);
        Assert.Equal(20_001, Values(tooLong, "about")[0].Length);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Moving_and_removing_redraw_the_form_and_save_nothing_over_a_newer_list()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PressAsync(client, await client.GetStringAsync(_page, Ct), "", ("about", "first"));
        var tab = await client.GetStringAsync(_page, Ct);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PressAsync(client, tab, "", ("about", "from another tab"));

        var moved = await PressAsync(client, tab, "MoveUp&tab=3");
        Assert.Equal(["Home", "Cooking", "Running"], Values(moved, ".label"));
        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        var removed = await PressAsync(client, moved, "RemoveTopic&tab=1&topic=1");
        Assert.Equal(["Product recalls", "Bread baking", "Kitchen tools", "Marathon training"], Values(removed, ".name"));
        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        removed = await PressAsync(client, removed, "RemoveTab&tab=2");
        Assert.Equal(["Home", "Running"], Values(removed, ".label"));
        Assert.Equal(BaseOf(tab), BaseOf(removed));

        var conflict = await PressAsync(client, removed);

        Assert.Contains("This list changed while you had it open.", conflict, StringComparison.Ordinal);
        Assert.Equal(["Home", "Running"], Values(conflict, ".label"));
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task A_tags_topics_and_restore_work_on_the_fields_too()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var sea = await ChooseAsync("Sea " + suffix);
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, InterestsTemplate.Text.Replace("Bread", "Sourdough", StringComparison.Ordinal));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, InterestsTemplate.Text);
        var page = await client.GetStringAsync(_page, Ct);
        var button = $"Add topics for Sea {suffix}</button>";
        Assert.Contains(button, page, StringComparison.Ordinal);

        // The name a save would read is one the tag has, or the list is too long: no button.
        var taken = await PressAsync(client, page, "AddTab", ("tabs[0].topics[0].name", $"Sea {suffix} news."));
        Assert.DoesNotContain(button, taken, StringComparison.Ordinal);
        Assert.DoesNotContain(button, await PressAsync(client, page, "AddTab", ("about", new string('a', 20_001))), StringComparison.Ordinal);

        var added = await PressAsync(client, page, "AddTopics", ("key", sea));

        Assert.Equal(["Home", "Running", "Cooking", $"Sea {suffix}"], Values(added, ".label"));
        Assert.Equal(BaseOf(page), BaseOf(added));
        Assert.DoesNotContain(button, added, StringComparison.Ordinal);

        var asked = await PressAsync(client, added, "Restore");
        Assert.Contains("You have changes that aren’t saved.", WebUtility.HtmlDecode(asked), StringComparison.Ordinal);
        Assert.Equal(4, Values(asked, ".label").Count);
        factory.Clock.Advance(TimeSpan.FromSeconds(2));
        var restored = await PressAsync(client, asked, "Restore");

        Assert.Contains("Sourdough baking", Values(restored, ".name"));
        Assert.Equal(3, Values(restored, ".label").Count);
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task The_views_switch_with_what_is_typed_and_a_hand_written_list_stays_text()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);
        var added = await PressAsync(client, page, "AddTab");

        var text = await PressAsync(client, added, "AsText", ("tabs[3].label", "Garden"));
        var form = await PressAsync(client, text, "AsForm");

        Assert.Contains("### Garden\n", Editor(WebUtility.HtmlDecode(text)), StringComparison.Ordinal);
        Assert.Equal(["Home", "Running", "Cooking", "Garden"], Values(form, ".label"));
        Assert.Empty(await RowsAsync());

        var byHand = "- [medium] Tides.";
        await PostAsync(client, byHand);
        var opened = await client.GetStringAsync(_page, Ct);
        Assert.DoesNotContain("The form can", opened, StringComparison.Ordinal);
        var refused = await PressAsync(client, opened, "AsForm");
        Assert.Contains("title\">The form can’t show this list.", WebUtility.HtmlDecode(refused), StringComparison.Ordinal);
        Assert.Equal(byHand, Editor(WebUtility.HtmlDecode(refused)));
    }

    /// <summary>The same rule as for a change of the tabs: a switch of views must not move <c>base</c> on.</summary>
    [Fact]
    public async Task Edit_as_text_keeps_the_version_the_form_started_from()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PressAsync(client, await client.GetStringAsync(_page, Ct), "", ("about", "first"));
        var tab = await client.GetStringAsync(_page, Ct);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PressAsync(client, tab, "", ("about", "from another tab"));

        var text = await PressAsync(client, tab, "AsText");

        Assert.Equal(BaseOf(tab), BaseOf(text));
        Assert.Contains("This list changed while you had it open.", await PressAsync(client, text), StringComparison.Ordinal);
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task Use_the_form_gives_back_the_typed_text_when_it_cannot_show_it()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, "- [medium] Stored.");

        var refused = await PressAsync(client, await client.GetStringAsync(_page, Ct), "AsForm", ("text", "- [medium] Typed."));

        Assert.Equal("- [medium] Typed.", Editor(WebUtility.HtmlDecode(refused)));
    }

    [Fact]
    public async Task An_untouched_form_of_a_list_without_a_line_end_writes_nothing()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var stored = InterestsTemplate.Text.Replace("Bread", "Sourdough", StringComparison.Ordinal).TrimEnd('\n');
        await PostAsync(client, stored);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var page = await client.GetStringAsync(_page, Ct);
        Assert.Contains("value=\"Home energy\"", page, StringComparison.Ordinal);

        await PressAsync(client, page);

        Assert.Equal(stored, Assert.Single(await RowsAsync()).Text);
    }

    [Theory]
    [InlineData("RemoveTab&tab=1", ".label", 2)]
    [InlineData("RemoveTopic&tab=1&topic=1", ".name", 4)]
    public async Task A_removing_press_counts_only_a_second_after_the_page_was_drawn(string handler, string fields, int left)
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);
        var all = Values(page, fields);

        factory.Clock.Advance(TimeSpan.FromMilliseconds(500));
        var soon = await PressAsync(client, page, handler, ("about", "typed"));
        factory.Clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(all, Values(soon, fields));
        Assert.Equal(["typed"], Values(soon, "about"));
        Assert.Equal(BaseOf(page), BaseOf(soon));
        Assert.DoesNotContain("Nothing is saved until you press Save.", soon, StringComparison.Ordinal);
        Assert.Equal(all, Values(await PressAsync(client, page, handler, ("drawn", "")), fields));
        Assert.Equal(all, Values(await PressAsync(client, page, handler, ("drawn", "999999999999999")), fields));
        // From the page the early press brought back: its time is a new one.
        Assert.Equal(left, Values(await PressAsync(client, soon, handler), fields).Count);
    }

    [Fact]
    public async Task An_index_without_its_fields_is_no_row_and_no_error()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var page = await client.GetStringAsync(_page, Ct);

        // The list of indexes replaces the fields' own numbers, so only what it names is there.
        var redrawn = await PressAsync(client, page, "AddTab", ("tabs.index", "zz"));
        Assert.Single(Values(redrawn, ".label"));
        var refused = await PressAsync(client, page, "", ("tabs[0].topics.index", "zz"));

        Assert.Contains("Add a topic to this tab, or remove the tab.", refused, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());
    }

    /// <summary>
    /// The limit is the server's, so this goes through Kestrel. The longest list is of characters that take the most
    /// bytes in a form post, in the form, with all the field names.
    /// </summary>
    [Fact]
    public async Task The_longest_list_fits_the_request_limit_and_a_longer_post_is_refused()
    {
        await using var factory = Factory();
        using var certificate = BrowserFixture.Certificate(); // the antiforgery cookie is Secure
        factory.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        factory.StartServer();
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()),
        };
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        var page = await client.GetStringAsync(_page, Ct);
        var document = new InterestsDocument("", "",
            [.. Enumerable.Range(0, 12).Select(t => new InterestsTab($"Tab {t}",
                [.. Enumerable.Range(0, 100).Where(n => n % 12 == t).Select(n => new InterestsTopicRow($"Topic {n}", "med", "d"))]))],
            "", "", "");
        var about = new string('語', InterestsInput.MaxChars - InterestsLayout.Write(document).Length - 1);
        var fields = FormFields.Of(await PressAsync(client, page, "AddTab")).Where(f => f.Key is "__RequestVerificationToken" or "view" or "base").ToList();
        fields.Add(new("about", about));
        for (var t = 0; t < 12; t++)
        {
            fields.Add(new($"tabs[{t}].label", document.Tabs[t].Label));
            for (var r = 0; r < document.Tabs[t].Topics.Count; r++)
            {
                var row = document.Tabs[t].Topics[r];
                fields.AddRange([new($"tabs[{t}].topics[{r}].name", row.Name), new($"tabs[{t}].topics[{r}].weight", row.Weight), new($"tabs[{t}].topics[{r}].details", row.Details)]);
            }
        }

        using var longest = new FormUrlEncodedContent(fields);
        using var saved = await client.PostAsync(_page, longest, Ct);
        fields.Add(new("skip", new string('語', 40_000)));
        using var tooLarge = new FormUrlEncodedContent(fields);
        using var refused = await client.PostAsync(_page, tooLarge, Ct);

        Assert.Equal(InterestsInput.MaxChars, Assert.Single(await RowsAsync()).Text.Length);
        Assert.False(refused.IsSuccessStatusCode);
        Assert.InRange((int)refused.StatusCode, 400, 499);
    }

    [Fact]
    public async Task The_largest_form_saves()
    {
        var largest = InterestsLayout.Write(new(
            "a", "iPhone",
            [.. Enumerable.Range(0, 12).Select(t => new InterestsTab($"Tab {t}",
                [.. Enumerable.Range(0, 100).Where(n => n % 12 == t).Select(n => new InterestsTopicRow($"Topic {n}", "low", "d"))]))],
            "b", "c", "d"));
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, largest);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var page = await client.GetStringAsync(_page, Ct);
        Assert.DoesNotContain("handler=AddTopic&", page, StringComparison.Ordinal);
        Assert.Contains("A list has at most 12 tabs.", page, StringComparison.Ordinal);

        await PressAsync(client, page, "", ("about", "changed"));

        Assert.Equal(largest.Replace("\na\n", "\nchanged\n", StringComparison.Ordinal), (await RowsAsync())[^1].Text);
    }

    private static async Task<string> BodyAsync(HttpResponseMessage response) =>
        System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));

    /// <summary>The textarea content as the browser would show it: one newline right after the tag is dropped.</summary>
    private static string Editor(string html)
    {
        var content = EditorRegex().Match(html).Groups[1].Value;
        return content.StartsWith("\r\n", StringComparison.Ordinal) ? content[2..]
            : content.StartsWith('\n') ? content[1..]
            : content;
    }

    private async Task<List<Interest>> RowsAsync()
    {
        await using var context = db.NewContext();
        return await context.Interests.AsNoTracking().OrderBy(i => i.Id).ToListAsync(Ct);
    }

    [Fact]
    public async Task A_new_user_sees_the_starter_list_and_nothing_is_stored()
    {
        await using var factory = Factory();
        using var client = Client(factory);

        var html = await GetAsync(client);

        Assert.Contains("value=\"Home energy\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("interests__aside", html, StringComparison.Ordinal);
        Assert.Contains("This is a starter list.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("interests__result", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<details class=\"disclosure\" open", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Restore previous", html, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Saving_stores_one_row_and_the_page_says_what_was_read_once()
    {
        await using var factory = Factory();
        using var client = Client(factory, follow: false);
        var text = "\n" + InterestsTemplate.Text; // an empty line on top: a list for the text view

        var response = await PostAsync(client, text);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(_page, response.Headers.Location?.OriginalString);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-tokama-temp=", StringComparison.Ordinal));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(text, row.Text);
        Assert.Equal(factory.Clock.GetUtcNow(), row.SavedAt);

        var after = await GetAsync(client);
        Assert.Contains("Saved. Tokama read 5 topics in 3 tabs: Home, Running, Cooking.", after, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(after, _result));
        Assert.DoesNotContain("This is a starter list.", after, StringComparison.Ordinal);
        Assert.DoesNotContain("<details class=\"disclosure\" open", after, StringComparison.Ordinal);
        Assert.Equal(text, Editor(after));
        Assert.DoesNotContain("Saved. Tokama read", await GetAsync(client), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_saved_line_names_no_time_even_with_a_schedule()
    {
        await using (var context = db.NewContext())
        {
            context.Schedules.Add(new Schedule
            {
                TimeZone = "Europe/Amsterdam",
                Days = [1, 2, 3, 4, 5, 6, 7],
                Times = [new TimeOnly(7, 0)],
                NextDueAt = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero),
                UpdatedAt = _now,
            });
            await context.SaveChangesAsync(Ct);
        }

        await using var factory = Factory();
        using var client = Client(factory);

        var html = await BodyAsync(await PostAsync(client, InterestsTemplate.Text.Replace("Bread", "Sourdough", StringComparison.Ordinal)));   // follows the redirect

        Assert.Contains("Your next digest uses this list.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_the_same_text_again_writes_nothing_and_still_confirms()
    {
        await using var factory = Factory();
        using var client = Client(factory);

        // A browser posts CRLF; the stored text is LF, and the comparison is on the stored form.
        var crlf = Doc(1).Replace("\n", "\r\n", StringComparison.Ordinal);
        var first = await BodyAsync(await PostAsync(client, crlf));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await BodyAsync(await PostAsync(client, crlf));

        Assert.Single(await RowsAsync());
        Assert.Contains("Saved. Tokama read 1 topic", first, StringComparison.Ordinal);
        Assert.Contains("Saved. Tokama read 1 topic", second, StringComparison.Ordinal);
        Assert.DoesNotContain("Restore previous", second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Problems_are_shown_with_the_typed_text_and_nothing_is_saved()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var text = "- [high] Home energy: a\n- [low] home energy: b\n- [high] Actively exploited vulnerabilities in anything\n";

        var response = await PostAsync(client, text);
        var html = await BodyAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Not saved yet. Two things to fix:", html, StringComparison.Ordinal);
        Assert.Contains("<li>Topic “Home energy” appears twice. Keep one.</li>", html, StringComparison.Ordinal);
        Assert.Contains("<li>“Actively exploited vulnerabilities in anything” needs to know what you use.", html, StringComparison.Ordinal);
        Assert.Equal(text, Editor(html));
        Assert.Contains("aria-invalid=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains($"<div id=\"interests-problems\" {_result}=\"autofocus\">", html, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(html, "interests__result"));
        Assert.DoesNotContain("This is a starter list.", html, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task The_length_cap_is_checked_on_the_normalized_text()
    {
        await using var factory = Factory();
        using var client = Client(factory, follow: false);

        var tooLong = await PostAsync(client, new string('a', 20_001));
        var tooLongHtml = await BodyAsync(tooLong);
        Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
        Assert.Contains("Your list is 20,001 characters long.", tooLongHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Add at least one topic line", tooLongHtml, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());

        var topic = "- [high] Foo: " + new string('a', 20_000 - 3 - 14);
        var exact = await PostAsync(client, "\r\n\r\n\r\n" + topic);
        Assert.Equal(HttpStatusCode.Redirect, exact.StatusCode);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(20_000, row.Text.Length);
        Assert.DoesNotContain('\r', row.Text);
    }

    [Fact]
    public async Task A_hidden_NUL_character_is_refused_with_a_message_and_nothing_is_saved()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var token = TokenRegex().Match(await client.GetStringAsync(_page, Ct)).Groups[1].Value;
        // ASP.NET refuses NUL in a urlencoded form itself (400); a multipart form reaches the page's own check.
        using var body = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new StringContent("0"), "base" },
            { new StringContent("- [high] Foo: x\n\0"), "text" },
        };

        var response = await client.PostAsync(_page, body, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("hidden character that can't be saved", await BodyAsync(response), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync());
    }

    [Theory]
    [InlineData("### Home\n- [high] home energy: x", "### Home\n- [high] Home energy: x")]   // case only
    [InlineData("### Home\n- [high] Topic 1: x", "### Home\n- [high] Topic 1: x\n")]          // a trailing newline
    public async Task A_small_edit_is_a_new_version(string before, string after)
    {
        await using var factory = Factory();
        using var client = Client(factory);

        await PostAsync(client, before);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, after);

        Assert.Equal([before, after], (await RowsAsync()).Select(r => r.Text));
    }

    [Fact]
    public async Task Current_is_the_greatest_saved_at_even_when_its_id_is_lower()
    {
        await using (var context = db.NewContext())
        {
            for (var k = 1; k <= 3; k++)
            {
                context.Interests.Add(new Interest { Text = $"### Home\n- [high] Seed {k}: x", SavedAt = _now.AddMinutes(-k) });
            }

            await context.SaveChangesAsync(Ct);
        }

        await using var factory = Factory();
        using var client = Client(factory);

        Assert.Equal("### Home\n- [high] Seed 1: x", Editor(await GetAsync(client)));
        Assert.Equal("### Home\n- [high] Seed 2: x", Editor(await BodyAsync(await PostAsync(client, null, _restore))));
    }

    [Fact]
    public async Task A_lone_surrogate_in_the_form_is_stored_as_text_not_an_error()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var token = TokenRegex().Match(await client.GetStringAsync(_page, Ct)).Groups[1].Value;
        using var body = new StringContent(
            $"__RequestVerificationToken={Uri.EscapeDataString(token)}&text={Uri.EscapeDataString("- [high] Foo: x\n")}%ED%A0%80",
            System.Text.Encoding.ASCII, "application/x-www-form-urlencoded");

        var response = await client.PostAsync(_page, body, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(await RowsAsync());
        Assert.DoesNotContain(row.Text, char.IsSurrogate);
    }

    [Fact]
    public async Task Restore_shows_the_previous_version_without_saving_it()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostAsync(client, Doc(1));
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await PostAsync(client, Doc(2));
        Assert.Contains("Restore previous", await GetAsync(client), StringComparison.Ordinal);

        var restored = await PostAsync(client, null, _restore);
        var html = await BodyAsync(restored);

        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(Doc(1), Editor(html));
        Assert.Contains("This is your previous version. It isn’t saved yet.", html, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(html, _result));
        Assert.DoesNotContain("Restore previous", html, StringComparison.Ordinal);
        Assert.Equal([Doc(1), Doc(2)], (await RowsAsync()).Select(r => r.Text));

        // The restored page is at ?handler=Restore. Its Save must reach the save handler: the edited text is a new
        // version, and Restore then goes back.
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var edited = Doc(1) + "\n- [low] Edited: y";
        await RenderedForm.SubmitAsync(client, restored, "text", ("base", BaseOf(html)), ("text", edited));
        Assert.Equal([Doc(1), Doc(2), edited], (await RowsAsync()).Select(r => r.Text));
        var after = await GetAsync(client);
        Assert.Equal(edited, Editor(after));
        Assert.Equal(Doc(2), Editor(await BodyAsync(await PostAsync(client, null, _restore))));
    }

    [Fact]
    public async Task Restore_with_nothing_before_the_current_version_goes_back_to_the_page()
    {
        await using var factory = Factory();
        using var client = Client(factory, follow: false);

        var none = await PostAsync(client, null, _restore);
        Assert.Equal(HttpStatusCode.Redirect, none.StatusCode);
        Assert.Empty(await RowsAsync());

        await PostAsync(client, Doc(1));
        Assert.DoesNotContain("Restore previous", await GetAsync(client), StringComparison.Ordinal);
        var one = await PostAsync(client, null, _restore);
        Assert.Equal(HttpStatusCode.Redirect, one.StatusCode);
        Assert.Equal(_page, one.Headers.Location?.OriginalString);
        Assert.Single(await RowsAsync());
    }

    [Fact]
    public async Task Only_the_newest_ten_versions_are_kept_and_age_is_saved_at_not_id()
    {
        await using (var context = db.NewContext())
        {
            // The higher the id, the older the saved_at.
            for (var k = 1; k <= 10; k++)
            {
                context.Interests.Add(new Interest { Text = $"### Home\n- [high] Seed {k}: x", SavedAt = _now.AddMinutes(-k) });
            }

            await context.SaveChangesAsync(Ct);
        }

        await using var factory = Factory();
        using var client = Client(factory);

        var html = await BodyAsync(await PostAsync(client, Doc(99)));

        var rows = await RowsAsync();
        Assert.Equal(10, rows.Count);
        Assert.DoesNotContain(rows, r => r.Text.Contains("Seed 10:", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Text.Contains("Seed 9:", StringComparison.Ordinal));
        Assert.Equal(Doc(99), Editor(html));
    }

    [Fact]
    public async Task Versions_saved_at_the_same_moment_are_ordered_by_id()
    {
        await using var factory = Factory();
        using var client = Client(factory);

        for (var n = 1; n <= 11; n++)
        {
            await PostAsync(client, Doc(n));
        }

        var rows = await RowsAsync();
        Assert.Equal(10, rows.Count);
        Assert.DoesNotContain(rows, r => r.Text == Doc(1));
        Assert.Equal(Doc(11), Editor(await GetAsync(client)));
        Assert.Equal(Doc(10), Editor(await BodyAsync(await PostAsync(client, null, _restore))));
    }

    [Theory]
    [InlineData(_page)]
    [InlineData(_restore)]
    public async Task A_post_without_the_antiforgery_token_is_refused(string url)
    {
        await using var factory = Factory();
        using var client = Client(factory);

        var response = await client.PostAsync(url, new FormUrlEncodedContent([new("text", Doc(1))]), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_signed_out_request_goes_to_sign_in()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString)
            .WithWebHostBuilder(b => b.ConfigureServices(services =>
                services.PostConfigure<AuthenticationOptions>(o => o.DefaultChallengeScheme = AuthSchemes.Cookie)));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });

        var response = await client.GetAsync(_page, Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/signin?returnUrl=%2Finterests", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_header_link_and_the_page_go_with_the_feature()
    {
        await using var on = new TokamaWebFactory(db.ConnectionString);
        await using var off = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["Interests:Enabled"] = "false" });
        using var onClient = Client(on);
        using var offClient = Client(off);

        Assert.Contains($"href=\"{_page}\"", await onClient.GetStringAsync("/settings/account", Ct), StringComparison.Ordinal);
        Assert.DoesNotContain($"href=\"{_page}\"", await offClient.GetStringAsync("/settings/account", Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await offClient.GetAsync(_page, Ct)).StatusCode);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();

    [GeneratedRegex("name=\"base\" value=\"([0-9]+)\"")]
    private static partial Regex BaseRegex();

    [GeneratedRegex("<textarea[^>]*id=\"interests-text\"[^>]*>(.*?)</textarea>", RegexOptions.Singleline)]
    private static partial Regex EditorRegex();
}
