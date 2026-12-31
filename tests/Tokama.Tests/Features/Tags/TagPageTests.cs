using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Tokama.Features.Tags;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Feeds.FeedsHarness;

namespace Tokama.Tests.Features.Tags;

/// <summary>
/// The page of a chosen tag, after an update of the file brought more feeds: request in; page, subscriptions and the
/// tag's row out.
/// </summary>
public sealed class TagPageTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task New_feeds_are_counted_until_the_page_is_seen_and_added_only_when_asked()
    {
        await ChooseAsync(Tag("a", "b"), Tag("other"));
        await using var factory = Factory(Tag("a", "b", "new-1", "new-2"), Tag("other"));
        using var reader = factory.CreateSignedInClient();

        var feeds = await reader.GetStringAsync("/feeds", Ct);
        var page = await reader.GetStringAsync("/feeds/tags/garden", Ct);
        var seen = await reader.GetStringAsync("/feeds", Ct);
        var again = await reader.GetStringAsync("/feeds/tags/garden", Ct);

        Assert.Contains("href=\"/feeds/tags/garden\">Garden<span class=\"chip chip--ok\">2 new</span></a>", Squeeze(feeds), StringComparison.Ordinal);
        Assert.Contains("href=\"/feeds/tags/other\">Other</a>", Squeeze(feeds), StringComparison.Ordinal);
        Assert.DoesNotContain("2 new", seen, StringComparison.Ordinal);
        // The new ones first, then the file's order; a feed Tokama has not read is named by its host.
        Assert.Equal(["new-1.example", "new-2.example", "a.example", "b.example"], Titles(page));
        Assert.Contains("2 new feeds in Garden", Text(again), StringComparison.Ordinal);
        Assert.Contains(">Add both</button>", again, StringComparison.Ordinal);
        Assert.Equal(2, Count(again, ">New</span>"));
        Assert.Equal(2, Count(again, ">In your feeds</span>"));
        Assert.Equal([Url("a"), Url("b"), Url("other")], await FollowedAsync());
        Assert.Equal([Url("new-1"), Url("new-2")], (await RowAsync()).Seen.Order(StringComparer.Ordinal));

        var added = await PostAsync(reader, "addNew");

        Assert.Equal("/feeds/tags/garden?added=2", added.Headers.Location?.OriginalString);
        var after = await reader.GetStringAsync("/feeds/tags/garden?added=2", Ct);
        Assert.Contains("Added 2 feeds. Tokama is reading them for the first time.", Text(after), StringComparison.Ordinal);
        Assert.DoesNotContain(">New</span>", after, StringComparison.Ordinal);
        Assert.Equal(["new-1.example", "new-2.example", "a.example", "b.example"], Titles(after));
        Assert.Equal(["a.example", "b.example", "new-1.example", "new-2.example"], Titles(await reader.GetStringAsync("/feeds/tags/garden", Ct)));
        Assert.DoesNotContain("new feed", after, StringComparison.Ordinal);
        Assert.Equal([Url("a"), Url("b"), Url("new-1"), Url("new-2"), Url("other")], await FollowedAsync());
        Assert.Equal([Url("a"), Url("b"), Url("new-1"), Url("new-2")], (await RowAsync()).Feeds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task One_new_feed_and_a_feed_the_reader_removed()
    {
        await ChooseAsync(Tag("a", "b"));
        await UnfollowAsync("b");
        await using var factory = Factory(new TagEntry("garden", "Garden", "About <i>it</i>", "", [Url("a"), Url("b"), Url("new")]));
        using var reader = factory.CreateSignedInClient();

        var feeds = await reader.GetStringAsync("/feeds", Ct);
        var page = await reader.GetStringAsync("/feeds/tags/garden", Ct);

        Assert.Contains("1 new</span>", feeds, StringComparison.Ordinal);
        Assert.Contains("1 new feed in Garden", Text(page), StringComparison.Ordinal);
        Assert.Contains("It came with the last update of Tokama. Your own feeds didn’t change.", Text(page), StringComparison.Ordinal);
        Assert.Contains(">Add it</button>", page, StringComparison.Ordinal);
        Assert.Contains("About &lt;i&gt;it&lt;/i&gt;", page, StringComparison.Ordinal);
        // The removed one can be added, and is no news.
        Assert.Equal(1, Count(page, ">New</span>"));
        Assert.Contains($"name=\"feed\" value=\"{Url("b")}\"", page, StringComparison.Ordinal);

        var added = await PostAsync(reader, "add", ("feed", Url("b")));

        Assert.Equal("/feeds/tags/garden?added=1", added.Headers.Location?.OriginalString);
        Assert.Contains(
            "Added 1 feed. Tokama is reading it for the first time.",
            Text(await reader.GetStringAsync("/feeds/tags/garden?added=1", Ct)), StringComparison.Ordinal);
        Assert.Equal([Url("a"), Url("b")], await FollowedAsync());
        foreach (var junk in new[] { "0", "16", "-1", "x" })
        {
            Assert.DoesNotContain("Added ", await reader.GetStringAsync($"/feeds/tags/garden?added={junk}", Ct), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_removed_feed_the_reader_had_before_the_tag_named_it_is_not_new()
    {
        await ChooseAsync(Tag("a"));
        await FollowAsync("x");
        await using var factory = Factory(Tag("a", "x"));
        using var reader = factory.CreateSignedInClient();
        await reader.GetStringAsync("/feeds", Ct);

        await RemoveAsync(reader, "x");

        await AssertNotNewAsync(reader, "garden", "x");
    }

    [Fact]
    public async Task A_removed_feed_the_reader_added_by_hand_after_an_update_is_not_new()
    {
        await ChooseAsync(Tag("a"));
        await using var factory = Factory(Tag("a", "x"));
        using var reader = factory.CreateSignedInClient();
        await reader.GetStringAsync("/feeds/tags/garden", Ct);
        await FollowAsync("x");
        await reader.GetStringAsync("/feeds", Ct);

        await RemoveAsync(reader, "x");

        await AssertNotNewAsync(reader, "garden", "x");
    }

    [Fact]
    public async Task A_removed_feed_that_moved_and_that_an_update_names_at_its_new_address_is_not_new()
    {
        await ChooseAsync(Tag("old"));
        await using (var context = db.NewContext())
        {
            // What the fetcher does after a permanent redirect.
            await context.Feeds.ExecuteUpdateAsync(set => set.SetProperty(f => f.Url, Url("moved")), Ct);
        }

        await using var factory = Factory(Tag("moved"));
        using var reader = factory.CreateSignedInClient();
        await reader.GetStringAsync("/feeds", Ct);

        await RemoveAsync(reader, "moved");

        await AssertNotNewAsync(reader, "garden", "moved");
    }

    [Fact]
    public async Task A_removed_feed_that_an_update_moves_to_another_chosen_tag_is_not_new()
    {
        await ChooseAsync(Tag("a", "b"), Tag("other"));
        await using (var older = Factory(Tag("a", "b"), Tag("other")))
        {
            using var before = older.CreateSignedInClient();
            await RemoveAsync(before, "b");
        }

        await using var factory = Factory(Tag("a"), Tag("other", "b"));
        using var reader = factory.CreateSignedInClient();

        await AssertNotNewAsync(reader, "other", "b");

        // The tag it came from is unticked: the other one still knows the address.
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(reader, "/feeds", "/feeds/tags", ("keys", "other"))).StatusCode);
        await AssertNotNewAsync(reader, "other", "b");
    }

    [Fact]
    public async Task Only_an_address_of_this_chosen_tag_can_be_added()
    {
        await ChooseAsync(Tag("a"), Tag("other"));
        await UnfollowAsync("a");
        await using var factory = Factory(
            Tag("a"), Tag("other"), TestTags.Tag("unchosen", "Unchosen"));
        using var reader = factory.CreateSignedInClient();

        HttpResponseMessage[] refused =
        [
            await PostAsync(reader, "add", ("feed", "https://evil.example/feed")),
            await PostAsync(reader, "add", ("feed", Url("other"))),
            await PostAsync(reader, "add"),
            await PostAsync(reader, "add", "unchosen", ("feed", "https://unchosen.example/feed")),
            await PostAsync(reader, "addNew", "unchosen"),
            await PostAsync(reader, "addNew", "no-such-tag"),
            await reader.GetAsync("/feeds/tags/unchosen", Ct),
            await reader.GetAsync("/feeds/tags/no-such-tag", Ct),
        ];
        using var body = new FormUrlEncodedContent([new("feed", Url("a"))]);
        var bare = await reader.PostAsync("/feeds/tags/garden?handler=add", body, Ct);

        Assert.All(refused, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Equal(HttpStatusCode.BadRequest, bare.StatusCode);
        Assert.Equal([Url("other")], await FollowedAsync());
        await using var context = db.NewContext();
        Assert.Equal(2, await context.Feeds.CountAsync(Ct));
    }

    [Fact]
    public async Task New_feeds_that_would_pass_the_feed_cap_are_not_added()
    {
        await ChooseAsync(Tag("a", "b"));
        await using var factory = Factory(3, Tag("a", "b", "new-1", "new-2"));
        using var reader = factory.CreateSignedInClient();

        var refused = await PostAsync(reader, "addNew");

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("The feeds of Garden would take you over 3 feeds.", Text(await BodyAsync(refused)), StringComparison.Ordinal);
        Assert.Equal([Url("a"), Url("b")], await FollowedAsync());
        Assert.Equal([Url("a"), Url("b")], (await RowAsync()).Feeds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Two_adds_at_once_add_each_feed_once_and_both_are_recorded()
    {
        await ChooseAsync(Tag("a"));
        await using var factory = Factory(Tag("a", "new-1", "new-2"));
        using var first = factory.CreateSignedInClient();
        using var second = factory.CreateSignedInClient();
        Task<HttpResponseMessage>[] adds;

        // Both stop at the start of their transaction while this one holds the database, and go on together.
        await using (var holder = db.NewContext())
        await using (var held = await holder.Database.BeginTransactionAsync(Ct))
        {
            adds = [PostAsync(first, "add", ("feed", Url("new-1"))), PostAsync(second, "add", ("feed", Url("new-2")))];
            await db.WaitForWritersAsync(2, Task.WhenAny(adds));

            await held.CommitAsync(Ct);
        }

        Assert.All(await Task.WhenAll(adds), r => Assert.Equal(HttpStatusCode.Redirect, r.StatusCode));
        Assert.Equal([Url("a"), Url("new-1"), Url("new-2")], await FollowedAsync());
        Assert.Equal([Url("a"), Url("new-1"), Url("new-2")], (await RowAsync()).Feeds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_feed_that_has_been_read_is_named_by_its_title()
    {
        await ChooseAsync(Tag("a"));
        await using (var context = db.NewContext())
        {
            await context.Feeds.ExecuteUpdateAsync(set => set.SetProperty(f => f.Title, "Night <Shift>"), Ct);
        }

        await using var factory = Factory(new TagEntry("garden", "Garden", "d", "", ["https://www.a.example/feed", Url("a")]));
        using var reader = factory.CreateSignedInClient();

        var page = await reader.GetStringAsync("/feeds/tags/garden", Ct);

        Assert.Equal(["a.example", "Night &lt;Shift&gt;"], Titles(page));
        Assert.Contains("<span>a.example</span>", page, StringComparison.Ordinal);
    }

    /// <summary>The feed can be added from the tag's page, and nothing calls it new.</summary>
    private static async Task AssertNotNewAsync(HttpClient reader, string key, string name)
    {
        var feeds = await reader.GetStringAsync("/feeds", Ct);
        var page = await reader.GetStringAsync($"/feeds/tags/{key}", Ct);
        Assert.DoesNotContain("new</span>", feeds, StringComparison.Ordinal);
        Assert.Contains($"name=\"feed\" value=\"{Url(name)}\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(">New</span>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("new feed", page, StringComparison.Ordinal);
    }

    /// <summary>The reader gets a feed by another way than the tag's page.</summary>
    private async Task FollowAsync(string name)
    {
        var feed = await SeedFeedAsync(db, Url(name), _now, name);
        await SeedSubscriptionAsync(db, feed, _now);
    }

    /// <summary>The Remove button of the Feeds page.</summary>
    private async Task RemoveAsync(HttpClient reader, string name)
    {
        await using var context = db.NewContext();
        var id = await context.Feeds.Where(f => f.Url == Url(name)).Select(f => f.Id).SingleAsync(Ct);
        var removed = await PostFormAsync(reader, "/feeds?handler=remove", ("feedId", id.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
    }

    private static TagEntry Tag(params string[] names) => names[0] == "other"
        ? TestTags.Tag("other", "Other", "", [.. names.Select(Url)])
        : TestTags.Tag("garden", "Garden", "", [.. names.Select(Url)]);

    private static string Url(string name) => $"https://{name}.example/feed";

    private static int Count(string page, string part) => page.Split(part).Length - 1;

    private static string Squeeze(string html) => Regex.Replace(html, @">\s+<", "><");

    private static string[] Titles(string page) =>
        [.. Regex.Matches(page, "class=\"row__title\">([^<]*)<").Select(m => m.Groups[1].Value)];

    /// <summary>The reader chooses the tags with the file as it was before the update.</summary>
    private async Task ChooseAsync(params TagEntry[] older)
    {
        await using var factory = Factory(older);
        using var reader = factory.CreateSignedInClient();
        var saved = await PostFormAsync(reader, "/feeds/tags", "/feeds/tags", [.. older.Select(t => ("keys", t.Key))]);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient reader, string handler, params (string, string)[] fields) =>
        PostAsync(reader, handler, "garden", fields);

    /// <summary>The token comes from the Feeds page: a tag that is not chosen has no page to take one from.</summary>
    private static Task<HttpResponseMessage> PostAsync(HttpClient reader, string handler, string key, params (string, string)[] fields) =>
        PostFormAsync(reader, "/feeds", $"/feeds/tags/{key}?handler={handler}", fields);

    private TokamaWebFactory Factory(params TagEntry[] tags) => Factory(200, tags);

    private TokamaWebFactory Factory(int feedCap, params TagEntry[] tags)
    {
        var settings = new Dictionary<string, string?> { ["Feeds:Max"] = feedCap.ToString(CultureInfo.InvariantCulture) };
        var factory = new TokamaWebFactory(db.ConnectionString, settings, testServices: TestTags.Catalog(tags));
        factory.ClientOptions.AllowAutoRedirect = false;
        return factory;
    }

    private async Task UnfollowAsync(string name)
    {
        await using var context = db.NewContext();
        await context.Subscriptions.Where(s => context.Feeds.Any(f => f.Id == s.FeedId && f.Url == Url(name))).ExecuteDeleteAsync(Ct);
    }

    private async Task<ChosenTag> RowAsync()
    {
        await using var context = db.NewContext();
        return await context.ChosenTags.SingleAsync(c => c.Key == "garden", Ct);
    }

    private async Task<List<string>> FollowedAsync()
    {
        await using var context = db.NewContext();
        var urls = await context.Feeds.Where(f => context.Subscriptions.Any(s => s.FeedId == f.Id))
            .Select(f => f.Url).ToListAsync(Ct);
        return [.. urls.Order(StringComparer.Ordinal)];
    }
}
