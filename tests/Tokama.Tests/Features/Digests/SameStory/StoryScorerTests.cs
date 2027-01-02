using Tokama.Features.Digests.Window;
using Tokama.Shared.Ai;
using Tokama.Shared.Ai.Providers.Anthropic;

namespace Tokama.Tests.Features.Digests.SameStory;

/// <summary>
/// The made-up test set for "the same story only once", and its scorer. Every answer in here is WRITTEN BY HAND to try the
/// scorer. None of them came from a model, and none says how well a model does.
/// </summary>
public sealed class StoryScorerTests
{
    private static readonly StoryDay _first = StoryDay.Load(1);
    private static readonly StoryDay _second = StoryDay.Load(2);

    [Fact]
    public void The_set_is_what_it_is_meant_to_be()
    {
        Assert.Equal((150, 60, 12, 15), (_first.Articles.Count, _second.Articles.Count, _first.Events.Count, _first.Traps!.Count));
        Assert.All(_first.Events.Values, ids => Assert.InRange(ids.Length, 2, 5));

        var stories = _first.Stories();
        Assert.All(_first.Traps, trap => Assert.NotEqual(stories[trap.Ids[0]], stories[trap.Ids[1]]));

        // What happens again or goes on the next day happened on the first.
        Assert.Subset(_first.Events.Keys.ToHashSet(), _second.Repeats!.Keys.Concat(_second.Updates!.Keys).ToHashSet());
        _second.Stories();

        var model = AiModelCatalog.Load(typeof(AnthropicProvider).Assembly, "Tokama.Shared.Ai.Providers.Anthropic.models.json")
            .Models.First(m => m.Enabled);
        foreach (var day in new[] { _first, _second })
        {
            Assert.All(day.Articles, a => Assert.EndsWith(".example", new Uri(a.Url).Host, StringComparison.Ordinal));

            // A digest leaves none of them out: no address or title twice, and no feed over its limit.
            var feeds = day.Articles.Select(a => a.Feed).Distinct().ToList();
            var candidates = day.Articles
                .Select((a, i) => (Article: a, Id: i, Published: DateTimeOffset.UnixEpoch.AddHours(-a.HoursAgo)))
                .Select(x => new WindowCandidate(
                    x.Id, feeds.IndexOf(x.Article.Feed), x.Article.Title, x.Article.Url, x.Published, Judgeable: true, x.Published))
                .ToList();
            Assert.Equal(day.Articles.Count, WindowSelector.Select(candidates, new WindowCaps(), model).Items.Count);
        }
    }

    [Fact]
    public void Neither_length_nor_place_shows_which_articles_belong_together()
    {
        foreach (var day in new[] { _first, _second })
        {
            var events = day.Events.Values
                .Concat(day.Repeats?.Values ?? [])
                .Concat(day.Updates?.Values.Select(u => u.Ids) ?? [])
                .SelectMany(ids => ids)
                .ToHashSet();
            var traps = (day.Traps ?? []).SelectMany(t => t.Ids).Where(id => !events.Contains(id)).ToHashSet();
            foreach (var group in day.Articles.GroupBy(a => events.Contains(a.Id) ? 0 : traps.Contains(a.Id) ? 1 : 2))
            {
                // A third short or empty, a third of a few paragraphs, a third long; nothing in between.
                var sizes = group.Select(a => a.Summary.Length).ToList();
                int[] shares =
                [
                    sizes.Count(n => n < 300), sizes.Count(n => n is >= 300 and <= 700), sizes.Count(n => n is >= 900 and <= 1500),
                ];
                Assert.Equal(sizes.Count, shares.Sum());
                Assert.All(shares, share => Assert.InRange(share, sizes.Count / 4, sizes.Count / 2));
            }
        }

        // The articles of an event do not stand together in the list.
        var place = _first.Articles.Select((a, i) => (a.Id, i)).ToDictionary(x => x.Id, x => x.i);
        Assert.All(_first.Events.Values, ids => Assert.True(ids.Max(id => place[id]) - ids.Min(id => place[id]) >= 30));
    }

    [Fact]
    public void A_first_day_answer_written_by_hand_is_counted()
    {
        ShownPick[] answer =
        [
            // Three of four on the event, and a trap merged into it.
            new("ingress-advisory", "ingress-news", "ingress-agg", "ingress-dos"),
            // The German report as a second pick of the same event.
            new("ingress-german"),
            // Two of three.
            new("dbext-list", "dbext-trade"),
            // A trap pair kept apart.
            new("pool-51"),
            new("pool-52"),
        ];

        var scores = StoryScorer.Score(_first, answer);

        Assert.Equal(
            [("ingress-advisory", "ingress-dos"), ("ingress-agg", "ingress-dos"), ("ingress-dos", "ingress-news")], scores.MergedDifferent);
        Assert.Equal(["ingress-bypass"], scores.DoublePicked);
        // 3 of the 6 pairs of the first event and 1 of the 3 of the second.
        Assert.Equal((4, 9), (scores.PairsFound, scores.PairsOfShown));
        Assert.Equal(_first.Events.Values.Sum(ids => ids.Length * (ids.Length - 1) / 2), scores.Pairs);
        Assert.Equal(["ingress-advisory", "ingress-german", "dbext-list", "pool-51", "pool-52"], scores.Picked);
        Assert.Equal(["dbext-corruption", "ingress-bypass"], StoryScorer.EventsShown(_first, answer).Order());
    }

    [Fact]
    public void An_event_shown_only_under_another_pick_counts_among_the_shown()
    {
        var scores = StoryScorer.Score(_first, [new ShownPick("pool-51", "yaml-research", "yaml-news")]);

        // One of the ten pairs of the five articles. Without those ten the share found would be one of none.
        Assert.Equal((1, 10), (scores.PairsFound, scores.PairsOfShown));
    }

    [Fact]
    public void A_second_day_answer_written_by_hand_is_counted()
    {
        ShownPick[] answer =
        [
            // News of an event, with a retelling of it named under it: news and retelling are not one story.
            new("u-ingress-advisory", "u-ingress-news", "r-ingress-mag"),
            // Retellings as picks: of an event the reader saw, and of one the reader did not.
            new("r-yaml-daily"),
            new("r-quake-mag"),
            // News that is only named under another pick is missed.
            new("n-agent-repo", "u-dbext-release"),
        ];

        var scores = StoryScorer.Score(
            _second, answer, new HashSet<string> { "ingress-bypass", "yaml-backdoor", "dbext-corruption" });

        Assert.Equal(["r-yaml-daily"], scores.RepeatsPicked);
        Assert.Equal(
            ["cloud-outage", "dbext-corruption", "jobs-layoffs", "kernel-flaw", "yaml-backdoor"],
            scores.UpdatesMissed.Order());
        Assert.Equal(
            [("r-ingress-mag", "u-ingress-advisory"), ("r-ingress-mag", "u-ingress-news"), ("n-agent-repo", "u-dbext-release")],
            scores.MergedDifferent);
        Assert.Empty(scores.DoublePicked);
    }
}
