using Tokama.Features.Digests.Window;
using Tokama.Shared.Ai;

namespace Tokama.Tests.Features.Digests.Window;

public sealed class WindowSelectorTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);

    private static AiModel Model(int context = 1_000_000, int output = 128_000) =>
        new("m", "M", true, context, output, new AiPrice(1, 1, 1, 1));

    /// <summary>Item <paramref name="id"/> was first seen <paramref name="id"/> minutes ago: a lower id is newer.</summary>
    private static WindowCandidate Item(long id, long feed = 1, string? title = null, string? url = null, bool judgeable = true) =>
        new(id, feed, title ?? $"Story number {id} of today", url, _now.AddMinutes(-id), judgeable, _now.AddMinutes(-id));

    private static IEnumerable<WindowCandidate> Feed(long feed, int firstId, int count, bool judgeable = true) =>
        Enumerable.Range(firstId, count).Select(i => Item(i, feed, judgeable: judgeable));

    private static WindowSelection Select(
        IEnumerable<WindowCandidate> items, WindowCaps? caps = null, AiModel? model = null, int? excerptCap = null) =>
        WindowSelector.Select([.. items], caps ?? new WindowCaps(), model ?? Model(), excerptCap);

    private static IEnumerable<long> Ids(WindowSelection selection) => selection.Items.Select(i => i.Id);

    [Fact]
    public void Under_the_caps_nothing_is_dropped_and_the_newest_comes_first()
    {
        var selection = Select([Item(3), Item(1), Item(2)]);

        Assert.Equal([1L, 2, 3], Ids(selection));
        Assert.Equal((3, 0, 1500), (selection.ItemsInWindow, selection.ItemsDropped, selection.ExcerptChars));
    }

    [Fact]
    public void Copies_of_a_story_keep_the_newest_one()
    {
        var selection = Select(
        [
            Item(1, url: "https://a.test/x"), Item(2, url: "https://a.test/x"),
            Item(3), Item(4),
            Item(5, title: "Fresh story about Rust compilers"), Item(6, title: "FRESH  story about Rust compilers!"),
            Item(7, title: "Weekly update!"), Item(8, title: "Weekly update!"),
            Item(9, title: "नई कहानी आज"), Item(10, title: "नई कहानी आज"),
        ]);

        // 4 and 3 have no URL, so they are not one story; a title under 4 words never de-duplicates, and combining
        // marks do not split a word into several.
        Assert.Equal([1L, 3, 4, 5, 7, 8, 9, 10], Ids(selection));
        Assert.Equal(8, selection.ItemsInWindow);
    }

    // An aggregator's bare entry that arrives after the original must not take its place: it can't be picked.
    [Fact]
    public void A_copy_with_text_stands_for_the_story_before_a_newer_one_without()
    {
        var selection = Select(
        [
            Item(1, feed: 2, url: "https://a.test/x", judgeable: false), Item(2, url: "https://a.test/x"),
            Item(3, title: "Fresh story about Rust compilers", judgeable: false),
            Item(4), Item(5, title: "Fresh story about Rust compilers"),
        ]);

        Assert.Equal([2L, 4, 5], Ids(selection));
    }

    // "Apple releases an emergency security update" can be another event a few days later.
    [Fact]
    public void One_title_is_one_story_only_for_articles_published_within_48_hours()
    {
        static WindowCandidate At(long id, string title, int? hoursAgo, string? url = null) =>
            Item(id, title: $"{title} in a general title", url: url) with
            {
                PublishedAt = hoursAgo is { } hours ? _now.AddHours(-hours) : null,
            };

        var selection = Select(
        [
            At(1, "close", 0), At(2, "close", 48),
            At(3, "far", 0), At(4, "far", 49),
            At(5, "undated", null), At(6, "undated", 0), At(7, "undated", null),
            At(8, "chain", 0), At(9, "chain", 40), At(10, "chain", 80),
            At(11, "address", 0, "https://a.test/x"), At(12, "other words", 200, "https://a.test/x"),
        ]);

        Assert.Equal([1L, 3, 4, 5, 6, 7, 8, 10, 11], Ids(selection));
        Assert.Equal([9L], selection.Copies[8]);
    }

    [Fact]
    public void Each_feed_keeps_only_its_newest_items()
    {
        var selection = Select([.. Feed(1, 1, 7), Item(20, feed: 2)], new WindowCaps { MaxPerFeed = 3 });

        Assert.Equal([1L, 2, 3, 20], Ids(selection));
        Assert.Equal((8, 4), (selection.ItemsInWindow, selection.ItemsDropped));
    }

    /// <summary>One fetch gives all its items one time, and inserts the newest entry first.</summary>
    [Fact]
    public void Items_seen_at_the_same_time_keep_the_lowest_ids()
    {
        var fetch = Enumerable.Range(1, 6).Select(i => Item(i) with { FirstSeenAt = _now }).ToList();
        var later = Item(7, feed: 2) with { FirstSeenAt = _now };

        var capped = Select([.. fetch.AsEnumerable().Reverse()], new WindowCaps { MaxPerFeed = 3 });
        // Feeds whose newest items tie take their turns by feed id.
        var shared = Select([later with { Id = 0 }, .. fetch], new WindowCaps { MaxItems = 1 });

        Assert.Equal([1L, 2, 3], Ids(capped));
        Assert.Equal([1L], Ids(shared));
    }

    [Fact]
    public void Over_the_cap_the_feeds_share_the_places_evenly_and_the_order_of_input_does_not_matter()
    {
        var items = Feed(1, 1, 300).Concat(Feed(2, 301, 300)).Concat(Feed(3, 601, 5)).ToList();
        var caps = new WindowCaps { MaxPerFeed = 1000 };

        var selection = Select(items, caps);

        var perFeed = selection.Items.GroupBy(i => i.FeedId).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal((198, 197, 5), (perFeed[1], perFeed[2], perFeed[3]));
        Assert.Equal((605, 205), (selection.ItemsInWindow, selection.ItemsDropped));
        Assert.Equal(Ids(selection).Order(), Ids(selection));

        var shuffled = items.ToArray();
        var random = new Random(19);
        for (var i = 0; i < 5; i++)
        {
            random.Shuffle(shuffled);
            Assert.Equal(Ids(selection), Ids(Select(shuffled, caps)));
        }
    }

    [Fact]
    public void Title_only_items_are_dropped_before_judgeable_ones()
    {
        var selection = Select([Item(1, judgeable: false), Item(2), Item(3, judgeable: false), Item(4)], new WindowCaps { MaxItems = 3 });

        Assert.Equal([1L, 2, 4], Ids(selection));
    }

    [Theory]
    [InlineData(100, 1_000_000, 128_000, 400, 100, 1500)]
    [InlineData(400, 1_000_000, 128_000, 400, 400, 625)]
    [InlineData(1000, 1_000_000, 128_000, 1000, 625, 400)] // the smallest excerpt lowers the number of items
    [InlineData(400, 128_000, 16_000, 400, 400, 460)] // a small model lowers the budget
    [InlineData(400, 128_000, 64_000, 400, 220, 400)]
    [InlineData(10, 30_000, 16_000, 400, 0, 0)] // no room at all
    public void The_excerpt_follows_the_budget_and_the_model(int items, int context, int output, int maxItems, int sent, int excerpt)
    {
        var selection = Select(
            Feed(1, 1, items), new WindowCaps { MaxItems = maxItems, MaxPerFeed = 10_000 }, Model(context, output));

        Assert.Equal((sent, excerpt), (selection.Items.Count, selection.ExcerptChars));
    }

    [Fact]
    public void A_halved_selection_does_not_grow_its_excerpts_back()
    {
        var selection = Select(Feed(1, 1, 1000), new WindowCaps { MaxItems = 312, MaxPerFeed = 1000 }, excerptCap: 400);

        Assert.Equal((312, 400), (selection.Items.Count, selection.ExcerptChars));
    }
}
