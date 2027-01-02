namespace Tokama.Tests.Features.Digests.SameStory;

/// <summary>One pick as the reader gets it: its article, and the articles named under it.</summary>
internal sealed record ShownPick(string Id, params string[] Also);

/// <param name="MergedDifferent">Pairs of different stories shown as one. The goal is none.</param>
/// <param name="DoublePicked">Stories that are two picks or more. The goal is none.</param>
/// <param name="PairsFound">Pairs of articles on one event that are shown as one.</param>
/// <param name="Pairs">All such pairs of the day.</param>
/// <param name="PairsOfShown">
/// Those of events of which an article is shown. Nothing can be found in an event that the digest leaves out.
/// </param>
/// <param name="RepeatsPicked">Picks that tell an event again which the reader was already shown. The goal is none.</param>
/// <param name="UpdatesMissed">Events with news of which no article is a pick. The goal is none.</param>
/// <param name="Picked">The articles that are picks, in their order.</param>
internal sealed record StoryScores(
    IReadOnlyList<(string, string)> MergedDifferent,
    IReadOnlyList<string> DoublePicked,
    int PairsFound,
    int Pairs,
    int PairsOfShown,
    IReadOnlyList<string> RepeatsPicked,
    IReadOnlyList<string> UpdatesMissed,
    IReadOnlyList<string> Picked);

/// <summary>Measures what a digest shows against the expected answer of its day. It reads no model answer.</summary>
internal static class StoryScorer
{
    /// <summary>The events of <paramref name="day"/> of which the reader saw any article.</summary>
    public static HashSet<string> EventsShown(StoryDay day, IReadOnlyList<ShownPick> picks)
    {
        var shown = picks.SelectMany(p => p.Also.Prepend(p.Id)).ToHashSet(StringComparer.Ordinal);
        return day.Events.Where(e => e.Value.Any(shown.Contains)).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <param name="shownBefore">On the second day: <see cref="EventsShown"/> of the first.</param>
    public static StoryScores Score(StoryDay day, IReadOnlyList<ShownPick> picks, IReadOnlySet<string>? shownBefore = null)
    {
        var stories = day.Stories();
        var groups = picks.Select(p => p.Also.Prepend(p.Id).ToHashSet(StringComparer.Ordinal)).ToList();

        var merged = groups
            .SelectMany(Pairs)
            .Where(pair => stories[pair.Item1] != stories[pair.Item2])
            .Distinct()
            .ToList();
        var doubled = picks.GroupBy(p => stories[p.Id], StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        var (found, all, ofShown) = (0, 0, 0);
        var picked = picks.Select(p => p.Id).ToList();
        foreach (var ids in day.Events.Values)
        {
            var pairs = Pairs(ids).ToList();
            all += pairs.Count;
            found += pairs.Count(pair => groups.Any(g => g.Contains(pair.Item1) && g.Contains(pair.Item2)));
            if (ids.Any(id => groups.Any(g => g.Contains(id))))
            {
                ofShown += pairs.Count;
            }
        }

        var repeats = (day.Repeats ?? new Dictionary<string, string[]>())
            .Where(r => shownBefore?.Contains(r.Key) == true)
            .SelectMany(r => r.Value)
            .ToHashSet(StringComparer.Ordinal);
        var missed = (day.Updates ?? new Dictionary<string, StoryUpdate>())
            .Where(u => !u.Value.Ids.Any(picked.Contains))
            .Select(u => u.Key)
            .ToList();
        return new StoryScores(merged, doubled, found, all, ofShown, [.. picked.Where(repeats.Contains)], missed, picked);
    }

    // Each pair once, the same way round whichever group it comes from.
    private static IEnumerable<(string, string)> Pairs(IEnumerable<string> ids)
    {
        var sorted = ids.Order(StringComparer.Ordinal).ToList();
        return sorted.SelectMany((first, i) => sorted.Skip(i + 1).Select(second => (first, second)));
    }
}
