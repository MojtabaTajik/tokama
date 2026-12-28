using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Digests.Run;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Digests.DigestAnswers;
using static Tokama.Tests.Features.Digests.DigestHarness;

namespace Tokama.Tests.Features.Digests;

/// <summary>Which items and which history reach the model.</summary>
public sealed class DigestWindowTests(PostgresFixture postgres) : DigestTestBase(postgres)
{
    private static readonly DateTimeOffset _now = DigestHarness.Now;

    private static List<string> Titles(DigestHarness harness) => [.. Block(harness, "items").Select(i => i.GetProperty("title").GetString()!)];

    private static List<JsonElement> Block(DigestHarness harness, string tag)
    {
        var message = harness.UserMessage(0);
        var json = message.Split($"<{tag}>\n")[1].Split($"\n</{tag}>")[0];
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    private static Pick Earlier(long? itemId = null, string title = "Before", string tab = "ai", string? url = null) =>
        new() { ItemId = itemId, Title = title, Tab = tab, Url = url, PublishedAt = _now.AddDays(-3) };

    private async Task<DigestHarness> RunAsync()
    {
        var harness = DigestHarness.Create(Db, [Answer(Json())]);
        await harness.RunAsync();
        return harness;
    }

    [Fact]
    public async Task The_first_window_is_the_last_26_hours()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.ItemAsync(world.FeedA, "edge", hoursAgo: 26);
        await world.ItemAsync(world.FeedA, "late", hoursAgo: 26.001);
        await world.ItemAsync(world.FeedA, "now", hoursAgo: 0);

        using var harness = await RunAsync();

        Assert.Equal(["The edge benchmark results"], Titles(harness));
    }

    [Theory]
    [InlineData(10, 12)] // two hours of overlap, no 26-hour floor
    [InlineData(480, 168)] // never more than 7 days
    public async Task A_later_window_starts_two_hours_before_the_last_good_one_ended(int lastOkHoursAgo, int windowHours)
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.ItemAsync(world.FeedA, "in", hoursAgo: windowHours - 0.5);
        await world.ItemAsync(world.FeedA, "out", hoursAgo: windowHours + 0.5);
        await world.EarlierDigestAsync(_now.AddHours(-lastOkHoursAgo));
        await world.EarlierDigestAsync(_now.AddHours(-1), DigestStatus.Failed, "ai_error"); // does not move the window

        using var harness = await RunAsync();

        Assert.Equal(["The in benchmark results"], Titles(harness));
        Assert.Equal(_now.AddHours(-windowHours), (await world.DigestAsync()).WindowStart);
    }

    [Fact]
    public async Task An_item_sent_before_is_not_offered_again()
    {
        var world = await DigestWorld.CreateAsync(Db);
        // All three lie in the window: an earlier digest that ended an hour ago makes it start three hours ago.
        var picked = await world.ItemAsync(world.FeedA, "picked", hoursAgo: 1.5);
        var passed = await world.ItemAsync(world.FeedA, "passed", hoursAgo: 2);
        var fresh = await world.ItemAsync(world.FeedA, "fresh", hoursAgo: 0.5);
        var earlier = await world.EarlierDigestAsync(_now.AddHours(-1), picks: Earlier(picked));
        await world.SentAsync(earlier, picked, passed);

        using var harness = await RunAsync();

        Assert.Equal(["The fresh benchmark results"], Titles(harness));
        Assert.Equal(1, (await world.DigestAsync()).ItemsInWindow);
    }

    /// <summary>
    /// A quiet feed whose one item is older than all 53 of a loud feed: two more than twice the cap per feed, and one.
    /// Loud item g is seen g seconds after the quiet one.
    /// </summary>
    private async Task<(DigestWorld World, DateTimeOffset Start)> LoudAndQuietAsync()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var start = _now.AddHours(-3);
        await using (var context = Db.NewContext())
        {
            context.Items.AddRange(Enumerable.Range(0, 54).Select(g => new Item
            {
                FeedId = g == 0 ? world.FeedB : world.FeedA,
                Guid = g.ToString(CultureInfo.InvariantCulture),
                Title = g.ToString(CultureInfo.InvariantCulture),
                Text = "text",
                PublishedAt = start.AddSeconds(g),
                FirstSeenAt = start.AddSeconds(g),
                ContentHash = [1],
            }));
            await context.SaveChangesAsync(Ct);
        }

        return (world, start);
    }

    [Fact]
    public async Task Only_the_newest_rows_of_each_feed_are_read_and_the_rest_are_counted()
    {
        var (world, start) = await LoudAndQuietAsync();

        await using var context = Db.NewContext();
        var store = new DigestStore(context, new FakeTimeProvider(_now), NullLogger<DigestStore>.Instance);
        var read = await store.CandidatesAsync(
            new Tokama.Shared.Data.Entities.Digest { WindowStart = start, WindowEnd = _now }, 80, 50, Ct);

        // The quiet feed's 0 and the loud feed's newest 50: not 1, 2 and 3.
        Assert.Equal(
            [0, .. Enumerable.Range(4, 50)], read.Items.Select(c => int.Parse(c.Title, CultureInfo.InvariantCulture)).Order());
        Assert.Equal(3, read.NotRead);
    }

    [Fact]
    public async Task The_counts_of_a_digest_include_the_rows_that_were_not_read()
    {
        var (world, _) = await LoudAndQuietAsync();

        using var harness = await RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((54, 26, 28), (digest.ItemsInWindow, digest.ItemsConsidered, digest.ItemsDropped));
    }

    [Fact]
    public async Task An_entry_that_was_old_when_first_seen_is_not_offered()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var week = await world.ItemAsync(world.FeedA, "week", hoursAgo: 1, age: new TimeSpan(6, 23, 0, 0));
        await world.ItemAsync(world.FeedA, "late", hoursAgo: 2, age: new TimeSpan(7, 1, 0, 0));
        await world.ItemAsync(world.FeedA, "years", hoursAgo: 3, age: TimeSpan.FromDays(3 * 365));
        var undated = await world.ItemAsync(world.FeedA, "undated", hoursAgo: 4, age: TimeSpan.Zero);
        var ahead = await world.ItemAsync(world.FeedA, "ahead", hoursAgo: 5, age: TimeSpan.FromMinutes(-30));

        using var harness = await RunAsync();

        Assert.Equal(
            ["The week benchmark results", "The undated benchmark results", "The ahead benchmark results"], Titles(harness));
        var digest = await world.DigestAsync();
        Assert.Equal((3, 0), (digest.ItemsInWindow, digest.ItemsDropped));
        // No row for the two old ones.
        Assert.Equal([week, undated, ahead], (await world.ItemsAsync(digest.Id)).Select(i => i.ItemId));
    }

    [Fact]
    public async Task An_aggregator_copy_of_an_earlier_pick_is_not_offered_again()
    {
        var world = await DigestWorld.CreateAsync(Db);

        // The original is outside the window; only its address can exclude the copy.
        var original = await world.ItemAsync(world.FeedA, "original", hoursAgo: 100, canonicalUrl: "https://news.test/story");
        await world.ItemAsync(world.FeedB, "copy", hoursAgo: 1, canonicalUrl: "https://news.test/story");
        await world.ItemAsync(world.FeedB, "nourl", hoursAgo: 2);
        await world.EarlierDigestAsync(_now.AddDays(-4), picks: Earlier(original));
        // A pick without an address must not hide what has one: NOT IN over a NULL is true for nothing.
        var unaddressed = await world.ItemAsync(world.FeedA, "noaddress", hoursAgo: 100);
        await world.EarlierDigestAsync(_now.AddDays(-3), picks: Earlier(unaddressed));

        using var harness = await RunAsync();

        Assert.Equal(["The nourl benchmark results"], Titles(harness));
    }

    [Fact]
    public async Task Only_followed_feeds_are_read()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.ItemAsync(world.FeedA, "mine", hoursAgo: 1);
        var unfollowed = await world.FeedAsync("Nobody", "https://nobody.test/feed.xml", subscribe: false);
        await world.ItemAsync(unfollowed, "unfollowed", hoursAgo: 1);

        using var harness = await RunAsync();

        Assert.Equal(["The mine benchmark results"], Titles(harness));
    }

    [Fact]
    public async Task Recent_picks_are_the_last_60_of_a_week_newest_first()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.FourItemsAsync();
        await world.EarlierDigestAsync(_now.AddDays(-8), picks: Earlier(title: "Too old"));
        await world.EarlierDigestAsync(
            _now.AddDays(-2),
            picks: [.. Enumerable.Range(1, 65).Select(i => Earlier(title: $"Two days {i}", tab: "gone"))]);
        await world.EarlierDigestAsync(_now.AddDays(-1), picks: Earlier(title: "Yesterday", url: "https://www.Example.com/x"));
        await world.EarlierDigestAsync(_now.AddHours(-3), DigestStatus.Failed, "ai_error", Earlier(title: "Of a failed run"));

        using var harness = await RunAsync();

        var recent = Block(harness, "recent_picks");
        Assert.Equal(60, recent.Count);
        Assert.Equal(
            """{"date":"2026-12-20","tab":"Machine learning","host":"example.com","title":"Yesterday"}""",
            JsonSerializer.Serialize(recent[0]));
        Assert.Equal("""{"date":"2026-12-19","tab":"Other","title":"Two days 1"}""", JsonSerializer.Serialize(recent[1]));
        Assert.Equal("Two days 59", recent[59].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Today_and_the_dates_of_earlier_picks_are_the_readers_local_dates()
    {
        var world = await DigestWorld.CreateAsync(Db);
        // UTC-11: it is still the 20th there, and 10:00 UTC on the 20th was the 19th.
        await world.SqlAsync($"UPDATE schedules SET time_zone = 'Pacific/Pago_Pago'");
        await world.FourItemsAsync();
        await world.EarlierDigestAsync(_now.AddHours(-20), picks: Earlier());

        using var harness = await RunAsync();

        Assert.Contains("<today>2026-12-20</today>", harness.UserMessage(0), StringComparison.Ordinal);
        Assert.Equal("2026-12-19", Assert.Single(Block(harness, "recent_picks")).GetProperty("date").GetString());
    }

    [Fact]
    public async Task Not_interested_lists_off_topic_and_shallow_ratings_of_the_last_30_days()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.FourItemsAsync();
        var titles = new[] { "Off " + new string('x', 200), "Shallow", "Duplicate", "Old", "Liked" };
        var digest = await world.EarlierDigestAsync(_now.AddDays(-40), picks: [.. titles.Select(t => Earlier(title: t))]);
        var picks = await world.PicksAsync(digest);
        (string Rating, string? Reason, int Days)[] states =
        [
            ("not_interested", "off_topic", 2), ("not_interested", "shallow", 1), ("not_interested", "duplicate", 1),
            ("not_interested", "off_topic", 31), ("worth_it", null, 1),
        ];
        for (var i = 0; i < states.Length; i++)
        {
            await world.SqlAsync(
                $"INSERT INTO pick_states (pick_id, rating, reason, rated_at) VALUES ({picks[i].Id}, {states[i].Rating}, {states[i].Reason}, {_now.AddDays(-states[i].Days)})");
        }

        // Thirty older ratings: only 30 lines are sent, the newest first.
        var more = await world.EarlierDigestAsync(
            _now.AddDays(-39), picks: [.. Enumerable.Range(1, 30).Select(i => Earlier(title: $"Older {i}"))]);
        await world.SqlAsync(
            $"INSERT INTO pick_states (pick_id, rating, reason, rated_at) SELECT id, 'not_interested', 'shallow', {_now.AddDays(-10)} FROM picks WHERE digest_id = {more}");

        using var harness = await RunAsync();

        var disliked = Block(harness, "not_interested");
        Assert.Equal(30, disliked.Count);
        Assert.Equal(["shallow", "off-topic"], disliked.Take(2).Select(d => d.GetProperty("reason").GetString()));
        Assert.Equal("Shallow", disliked[0].GetProperty("title").GetString());
        var cut = disliked[1].GetProperty("title").GetString()!;
        Assert.True(cut.Length <= 150 && cut.StartsWith("Off x", StringComparison.Ordinal));
    }
}
