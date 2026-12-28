using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Tokama.Features.Digests.Run;
using Tokama.Features.Tags;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Feeds.FeedsHarness;

namespace Tokama.Tests.Features.Tags;

/// <summary>A reader chooses starter tags: request in; response, subscriptions and chosen tags out.</summary>
public sealed class TagsTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const long _reader = TestOwner.Id;

    [Fact]
    public async Task Choosing_a_tag_adds_its_feeds_once_and_they_reach_the_digest_window()
    {
        var own = await FeedAsync("own", withItem: true);
        await SeedSubscriptionAsync(db, own, _now);
        var fresh = await FeedAsync("fresh", withItem: true);
        await using var factory = Factory([TestTags.Tag("garden", "Garden", "", Url("own"), Url("fresh"), Url("unread"))]);
        using var reader = factory.CreateSignedInClient();

        var saved = await SaveAsync(reader, "garden");

        Assert.Equal("/feeds", saved.Headers.Location?.OriginalString);
        Assert.Equal([Url("fresh"), Url("own"), Url("unread")], await FollowedAsync());
        Assert.Equal(Sorted(own, fresh), await WindowFeedsAsync());
        var row = Assert.Single(await ChosenAsync());
        Assert.Equal(("garden", _now), (row.Key, row.ChosenAt));
        Assert.Equal([Url("own"), Url("fresh"), Url("unread")], row.Feeds);
        await using (var context = db.NewContext())
        {
            var unread = await context.Feeds.SingleAsync(f => f.Url == Url("unread"), Ct);
            Assert.Equal((FeedStatus.Active, _now, (DateTimeOffset?)null), (unread.Status, unread.NextFetchAt, unread.LastFetchedAt));
        }

        // The feeds are the reader's own now: one they remove does not come back with the next save.
        await PostFormAsync(reader, "/feeds?handler=remove", ("feedId", own.ToString(CultureInfo.InvariantCulture)));
        await SaveAsync(reader, "garden");

        Assert.Equal([Url("fresh"), Url("unread")], await FollowedAsync());
        Assert.Contains("href=\"/feeds/tags/garden\">Garden</a>", await reader.GetStringAsync("/feeds", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_file_changes_nobodys_feeds()
    {
        await using (var factory = Factory(
            [TestTags.Tag("kept", "Kept", "", Url("a"), Url("b")), TestTags.Tag("gone", "Gone", "", Url("c"))]))
        {
            using var before = factory.CreateSignedInClient();
            await SaveAsync(before, "kept", "gone");
        }

        await using var changed = Factory([TestTags.Tag("kept", "Kept", "", Url("a"), Url("new"))]);
        using var reader = changed.CreateSignedInClient();
        var feeds = await reader.GetStringAsync("/feeds", Ct);

        await SaveAsync(reader, "kept");

        Assert.Equal([Url("a"), Url("b"), Url("c")], await FollowedAsync());
        var rows = await ChosenAsync();
        Assert.Equal(["gone", "kept"], rows.Select(r => r.Key));
        Assert.Equal([Url("a"), Url("b")], rows[1].Feeds);
        Assert.DoesNotContain("Gone", feeds, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"gone\"", await reader.GetStringAsync("/feeds/tags", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unticking_keeps_the_feeds_and_ticking_again_adds_only_what_is_missing()
    {
        await using var factory = Factory([TestTags.Tag("garden", "Garden", "", Url("a"), Url("b"))]);
        using var reader = factory.CreateSignedInClient();
        await SaveAsync(reader, "garden");

        await SaveAsync(reader);

        Assert.Empty(await ChosenAsync());
        Assert.Equal([Url("a"), Url("b")], await FollowedAsync());

        await using (var context = db.NewContext())
        {
            var a = await context.Feeds.Where(f => f.Url == Url("a")).Select(f => f.Id).SingleAsync(Ct);
            await context.Subscriptions.Where(s => s.FeedId == a).ExecuteDeleteAsync(Ct);
        }

        await SaveAsync(reader, "garden");

        Assert.Equal([Url("a"), Url("b")], await FollowedAsync());
        Assert.Single(await ChosenAsync());
    }

    [Fact]
    public async Task A_thirteenth_tag_is_refused_and_keeps_the_ticks()
    {
        var tags = Enumerable.Range(1, 13).Select(i => TestTags.Tag($"tag-{i}", $"Tag {i}")).ToList();
        await using var factory = Factory(tags);
        using var reader = factory.CreateSignedInClient();
        await SaveAsync(reader, "tag-1");

        var refused = await SaveAsync(reader, [.. tags.Skip(1).Select(t => t.Key)]);
        var all = await SaveAsync(reader, [.. tags.Select(t => t.Key)]);

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode); // 12 with the first one unticked
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Contains("You can choose up to 12 tags. Untick one first.", Text(await BodyAsync(all)), StringComparison.Ordinal);
        Assert.Equal(13, (await BodyAsync(all)).Split("checked=\"checked\"").Length - 1);
        Assert.Equal(12, (await ChosenAsync()).Count);
        Assert.Equal(13, (await FollowedAsync()).Count);
    }

    [Fact]
    public async Task Tags_that_would_pass_the_feed_cap_are_refused_and_nothing_changes()
    {
        await using var factory = Factory(
            [TestTags.Tag("one", "One"), TestTags.Tag("two", "Two"), TestTags.Tag("big", "Big", "", Url("x"), Url("y"))], feedCap: 2);
        using var reader = factory.CreateSignedInClient();
        await SaveAsync(reader, "one");

        var refused = await SaveAsync(reader, "two", "big"); // unticks "one" as well

        Assert.Contains("The feeds of Big would take you over 2 feeds.", Text(await BodyAsync(refused)), StringComparison.Ordinal);
        Assert.Equal(["one"], (await ChosenAsync()).Select(c => c.Key));
        Assert.Equal([Url("one")], await FollowedAsync());
        await using var context = db.NewContext();
        Assert.Equal(1, await context.Feeds.CountAsync(Ct));
    }

    [Theory]
    [InlineData(200, 13)] // the limit of 12 tags
    [InlineData(12, 14)] // the feed cap
    public async Task Two_saves_at_once_pass_no_limit(int feedCap, int tagCount)
    {
        var tags = Enumerable.Range(1, tagCount).Select(i => TestTags.Tag($"tag-{i}", $"Tag {i}")).ToList();
        await using var factory = Factory(tags, feedCap);
        using var first = factory.CreateSignedInClient();
        using var second = factory.CreateSignedInClient();
        var eleven = tags.Take(11).Select(t => t.Key).ToArray();
        await SaveAsync(first, eleven);

        // Both saves stop at the account row, which this holds, and go on together.
        await using var holder = new NpgsqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var held = await holder.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT 1 FROM account WHERE id = 1 FOR UPDATE", holder, held))
        {
            await command.ExecuteScalarAsync(Ct);
        }

        var saves = new[]
        {
            PostFormAsync(first, "/feeds/tags", "/feeds/tags", [.. eleven.Append(tags[11].Key).Select(k => ("keys", k))]),
            PostFormAsync(second, "/feeds/tags", "/feeds/tags", [.. eleven.Append(tags[12].Key).Select(k => ("keys", k))]),
        };
        await using (var context = db.NewContext())
        {
            while (await context.Database.SqlQuery<int>(
                       $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                       .SingleAsync(Ct) < 2)
            {
                Assert.DoesNotContain(saves, s => s.IsCompleted);
                await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
            }
        }

        await held.CommitAsync(Ct);
        await Task.WhenAll(saves);

        Assert.Equal(12, (await ChosenAsync()).Count);
        Assert.Equal(Math.Min(feedCap, 13), (await FollowedAsync()).Count);
    }

    [Fact]
    public async Task An_unknown_key_does_nothing_and_a_post_needs_an_antiforgery_token()
    {
        await using var factory = Factory([TestTags.Tag("garden", "Garden")]);
        using var reader = factory.CreateSignedInClient();

        var unknown = await SaveAsync(reader, "no-such-tag");
        using var body = new FormUrlEncodedContent([new("keys", "garden")]);
        var bare = await reader.PostAsync("/feeds/tags", body, Ct);

        Assert.Equal(HttpStatusCode.Redirect, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, bare.StatusCode);
        Assert.Empty(await ChosenAsync());
        Assert.Empty(await FollowedAsync());
    }

    [Fact]
    public async Task The_picker_is_for_a_reader_with_no_feed_and_no_tag()
    {
        await using var factory = Factory([TestTags.Tag("garden", "Garden & <b>")]);
        using var reader = factory.CreateSignedInClient();

        var first = await reader.GetStringAsync("/feeds", Ct);
        await SaveAsync(reader, "garden");
        await using (var context = db.NewContext())
        {
            await context.Subscriptions.ExecuteDeleteAsync(Ct);
        }

        // No feed left, but the tag is chosen: ticking it in a picker would add nothing.
        var emptied = await reader.GetStringAsync("/feeds", Ct);

        Assert.Contains("Each tag is a list of good feeds. Tick what you want to read about and they become your feeds.", first, StringComparison.Ordinal);
        Assert.Contains("Add these feeds</button>", first, StringComparison.Ordinal);
        Assert.Contains("Garden &amp; &lt;b&gt;", first, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", first, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"keys\"", emptied, StringComparison.Ordinal);
        Assert.Contains("Your tags</h2>", emptied, StringComparison.Ordinal);
        Assert.Contains("href=\"/feeds/tags/garden\">Garden &amp; &lt;b&gt;</a>", emptied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_feature_off_there_is_no_tag_page_and_no_card_and_interests_still_work()
    {
        await using var factory = Factory([TestTags.Tag("garden", "Garden")], off: "Tags:Enabled");
        using var reader = factory.CreateSignedInClient();

        var feeds = await reader.GetStringAsync("/feeds", Ct);

        Assert.DoesNotContain("name=\"keys\"", feeds, StringComparison.Ordinal);
        Assert.DoesNotContain("/feeds/tags", feeds, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync("/feeds/tags", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/interests", Ct)).StatusCode);
    }

    [Fact]
    public async Task Without_the_feeds_feature_no_tag_is_recorded_as_chosen()
    {
        await using var factory = Factory([TestTags.Tag("garden", "Garden")], off: "Feeds:Enabled");
        using var reader = factory.CreateSignedInClient();

        var saved = await SaveAsync(reader, "garden");

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Empty(await ChosenAsync());
    }

    private TokamaWebFactory Factory(IReadOnlyList<TagEntry> tags, int feedCap = 200, string? off = null)
    {
        var settings = new Dictionary<string, string?> { ["Feeds:Max"] = feedCap.ToString(CultureInfo.InvariantCulture) };
        if (off is not null)
        {
            settings[off] = "false";
        }

        var factory = new TokamaWebFactory(db.ConnectionString, settings, testServices: TestTags.Catalog(tags));
        factory.ClientOptions.AllowAutoRedirect = false;
        return factory;
    }

    private static string Url(string name) => $"https://{name}.example/feed";

    private static long[] Sorted(params long[] ids) => [.. ids.Order()];

    private static Task<HttpResponseMessage> SaveAsync(HttpClient reader, params string[] keys) =>
        PostFormAsync(reader, "/feeds/tags", "/feeds/tags", [.. keys.Select(k => ("keys", k))]);

    private async Task<long> FeedAsync(string name, bool withItem = false)
    {
        var feed = await SeedFeedAsync(db, Url(name), _now, name);
        if (withItem)
        {
            await SeedItemAsync(db, feed, _now, _now);
        }

        return feed;
    }

    private async Task<List<ChosenTag>> ChosenAsync()
    {
        await using var context = db.NewContext();
        return await context.ChosenTags.OrderBy(c => c.Key).ToListAsync(Ct);
    }

    /// <summary>The addresses the reader follows.</summary>
    private async Task<List<string>> FollowedAsync()
    {
        await using var context = db.NewContext();
        var urls = await context.Feeds.Where(f => context.Subscriptions.Any(s => s.FeedId == f.Id))
            .Select(f => f.Url).ToListAsync(Ct);
        return [.. urls.Order(StringComparer.Ordinal)];
    }

    /// <summary>The feeds whose items the reader's next digest would choose from.</summary>
    private async Task<long[]> WindowFeedsAsync()
    {
        await using var context = db.NewContext();
        var store = new DigestStore(context, TimeProvider.System, NullLogger<DigestStore>.Instance);
        var window = new Tokama.Shared.Data.Entities.Digest { WindowStart = _now.AddDays(-1), WindowEnd = _now.AddDays(1) };
        return Sorted([.. (await store.CandidatesAsync(window, 0, 100, Ct)).Items.Select(c => c.FeedId).Distinct()]);
    }
}
