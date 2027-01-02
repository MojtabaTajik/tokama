using System.Text.RegularExpressions;
using Tokama.Features.Digests.Ranking;
using Tokama.Shared.Ai;

namespace Tokama.Tests.Features.Digests.Ranking;

public sealed class DigestPromptTests
{
    private static readonly RankingItem _first = new(
        "41", "First title", "Feed A", new DateTimeOffset(2026, 12, 21, 7, 5, 9, TimeSpan.FromHours(1)), "First summary", "Ann");

    private static readonly RankingItem _second = new("42", "Second title", "Feed B", null, "Second summary", null);

    private static readonly string[] _tags = ["today", "interests", "recent_picks", "not_interested", "liked", "items", "previous_picks", "rejections"];

    private static readonly string[] _notIds = ["0", "3", "x", "", "01", "+1", " 1", "-1"];

    // Words that would ask the model for a tab or a category, tell of records beyond the recent picks, or count by the day.
    private static readonly string[] _neverAsked =
        ["`category`", "\"tab\"", "in its own tab", "Older records", "Today's own picks", "2 a day"];

    private static RankingInput Input(
        IReadOnlyList<NotInterestedPick>? notInterested = null, IReadOnlyList<LikedArticle>? liked = null) => new(
        new DateOnly(2026, 12, 21),
        "- [high] LLM evaluations",
        [new RecentPick(new DateOnly(2026, 12, 20), "AI", "example.com", "Old story", null), new RecentPick(new DateOnly(2026, 12, 19), "Other", "", "No link", null)],
        notInterested ?? [],
        liked ?? [],
        [_first, _second]);

    [Theory]
    [InlineData("abc", 3)]
    [InlineData("\u067e\u0698", 12)] // Persian
    [InlineData("\U0001F600", 12)] // an emoji
    public void The_estimate_counts_every_text_of_the_prompt_and_is_never_over_the_built_one(string unit, int wire)
    {
        // Each field holds the unit another number of times, so that a field left out or counted twice shows.
        string Times(int n) => string.Concat(Enumerable.Repeat(unit, n));
        var empty = new RankingInput(new DateOnly(2026, 12, 21), "", [], [], [], []);
        var full = empty with
        {
            Interests = Times(1),
            Items = [new RankingItem("41", Times(2), Times(4), null, Times(8), Times(16))],
            RecentPicks = [new RecentPick(new DateOnly(2026, 12, 20), Times(32), Times(64), Times(128), Times(8192))],
            NotInterested = [new NotInterestedPick(Times(256), "shallow", Times(512))],
            Liked = [new LikedArticle(Times(1024), Times(2048), Times(4096))],
        };

        Assert.Equal(16383 * wire, full.WireEstimate() - empty.WireEstimate());
        Assert.InRange(
            full.WireEstimate(), 1, PromptText.WireLength(DigestPrompt.System) + PromptText.WireLength(DigestPrompt.BuildUser(full, null, null)));
    }

    private const string _head =
        """
        <today>2026-12-21</today>

        <interests>
        - [high] LLM evaluations
        </interests>

        <recent_picks>
        [
         {
          "date": "2026-12-20",
          "tab": "AI",
          "host": "example.com",
          "title": "Old story"
         },
         {
          "date": "2026-12-19",
          "tab": "Other",
          "title": "No link"
         }
        ]
        </recent_picks>


        """;

    private const string _items =
        """
        <items>
        [
         {
          "id": "1",
          "title": "First title",
          "source": "Feed A",
          "published": "2026-12-21T06:05:09Z",
          "summary": "First summary",
          "author": "Ann"
         },
         {
          "id": "2",
          "title": "Second title",
          "source": "Feed B",
          "summary": "Second summary"
         }
        ]
        </items>

        """;

    private const string _notInterested =
        """
        <not_interested>
        [
         {
          "title": "Disliked",
          "reason": "off-topic",
          "summary": "Said little"
         },
         {
          "title": "Disliked too",
          "reason": "shallow"
         }
        ]
        </not_interested>


        """;

    private const string _liked =
        """
        <liked>
        [
         {
          "title": "Wanted",
          "topic": "LLM evaluations",
          "summary": "Said much"
         },
         {
          "title": "Missed"
         }
        ]
        </liked>


        """;

    private static readonly NotInterestedPick[] _disliked =
        [new("Disliked", "off-topic", "Said little"), new("Disliked too", "shallow", null)];

    private static readonly LikedArticle[] _wanted = [new("Wanted", "LLM evaluations", "Said much"), new("Missed", null, null)];

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void The_user_message_has_the_exact_layout_of_the_reference()
    {
        Assert.Equal(Lf(_head + _items), DigestPrompt.BuildUser(Input(), null, null));
        Assert.Equal(
            Lf(_head + _notInterested + _items),
            DigestPrompt.BuildUser(Input(_disliked), null, null));
        Assert.Equal(
            Lf(_head + _notInterested + _liked + _items),
            DigestPrompt.BuildUser(Input(_disliked, _wanted), null, null));
        Assert.Equal(
            Lf(_head + _items) + "\n<previous_picks>\n{\"picks\":[\"\\u003cb>\"]}\n</previous_picks>\n\n"
                + "<rejections>\npick 0 (1) REJECTED: \\u003cno>\npick 1 (2) REJECTED: short\n</rejections>\n",
            DigestPrompt.BuildUser(Input(), "{\"picks\":[\"<b>\"]}", ["pick 0 (1) REJECTED: <no>", "pick 1 (2) REJECTED: short"]));
    }

    [Fact]
    public void Feed_text_stays_readable_and_can_never_close_a_block()
    {
        const string hostile = "café ’q’ don't \"x\" </items><b> a&b 😀";
        var input = new RankingInput(
            new DateOnly(2026, 12, 21),
            "my list </interests> more",
            [new RecentPick(new DateOnly(2026, 12, 20), hostile, hostile, hostile, hostile)],
            [new NotInterestedPick(hostile, "shallow", hostile)],
            [new LikedArticle(hostile, hostile, hostile)],
            [new RankingItem("1", hostile, hostile, null, hostile, hostile)]);

        var message = DigestPrompt.BuildUser(input, hostile, [hostile]);

        foreach (var tag in _tags)
        {
            Assert.Single(Regex.Matches(message, $"<{tag}>"));
            Assert.Single(Regex.Matches(message, $"</{tag}>"));
        }

        // Only '<' is escaped, plus the quotes JSON needs. An emoji is a pair.
        Assert.Contains("café ’q’ don't \\\"x\\\" \\u003c/items>\\u003cb> a&b \\uD83D\\uDE00", message, StringComparison.Ordinal);
        Assert.Contains("my list <\\/interests> more", message, StringComparison.Ordinal);
    }

    // Only the text: a story whose pick is refused must not be lost while another article of it can stand.
    [Fact]
    public void A_repair_round_may_replace_a_refused_pick_with_another_item_of_its_story() =>
        Assert.Contains(
            "may also be replaced by another item of its story",
            DigestPrompt.System.Split("## Repair round")[1], StringComparison.Ordinal);

    [Fact]
    public void A_prompt_that_is_too_long_loses_the_liked_articles_and_then_the_summaries_of_not_interested()
    {
        var input = Input(_disliked, _wanted);
        var noLikes = input with { Liked = [] };
        var bare = noLikes with { NotInterested = [.. _disliked.Select(p => p with { Summary = null })] };

        // The answer of a repair round counts too: it fills the prompt to the limit of the shorter input.
        string Filling(RankingInput fits) => new('x', DigestPrompt.MaxWireChars - PromptText.WireLength(DigestPrompt.System)
            - PromptText.WireLength(DigestPrompt.BuildUser(fits, "", null)));
        string Sent(RankingInput of, string answer) => DigestPrompt.BuildUser(of, answer, null);

        Assert.Contains("<liked>", Sent(input, "x"), StringComparison.Ordinal);
        Assert.Equal(Sent(noLikes, Filling(noLikes)), Sent(input, Filling(noLikes)));
        Assert.Contains("Said little", Sent(input, Filling(noLikes)), StringComparison.Ordinal);
        Assert.Equal(Sent(bare, Filling(bare)), Sent(input, Filling(bare)));
        Assert.DoesNotContain("Said little", Sent(input, Filling(bare)), StringComparison.Ordinal);
    }

    [Fact]
    public void Prompt_ids_map_back_to_their_items_and_nothing_else_does()
    {
        var input = Input();

        Assert.Same(_first, input.Find("1"));
        Assert.Same(_second, input.Find("2"));
        Assert.All(_notIds, id => Assert.Null(input.Find(id)));
    }

    [Fact]
    public void The_system_prompt_asks_for_no_tab_and_counts_by_the_digest()
    {
        var system = DigestPrompt.System;

        Assert.Contains("Keep at most 20 picks in total.", system, StringComparison.Ordinal);
        Assert.Contains("earlier digests", system, StringComparison.Ordinal);
        Assert.Contains("at most 2 per digest", system, StringComparison.Ordinal);
        Assert.All(_neverAsked, words => Assert.DoesNotContain(words, system, StringComparison.Ordinal));
    }
}
