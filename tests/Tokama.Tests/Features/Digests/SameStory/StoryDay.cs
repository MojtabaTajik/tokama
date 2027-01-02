using System.Text.Json;

namespace Tokama.Tests.Features.Digests.SameStory;

/// <summary>
/// One day of made-up feed entries with the answer a person would give, from <c>Fixtures/SameStory</c>. The ids name the
/// article in the expected answer only: a model sees each article by its place in the list.
/// </summary>
/// <param name="RunAt">When the digest of the day runs. An article is its <c>hoursAgo</c> older.</param>
/// <param name="Articles">Newest first, as a digest sends them.</param>
/// <param name="Events">Events told by several articles of this day.</param>
/// <param name="Repeats">Second day: articles that tell an event of the first day again with nothing new.</param>
/// <param name="Updates">Second day: real news on an event of the first day.</param>
/// <param name="Traps">Two articles that look like one story and are two.</param>
internal sealed record StoryDay(
    DateTimeOffset RunAt,
    string? Interests,
    IReadOnlyList<StoryArticle> Articles,
    IReadOnlyDictionary<string, string[]> Events,
    IReadOnlyDictionary<string, string[]>? Repeats,
    IReadOnlyDictionary<string, StoryUpdate>? Updates,
    IReadOnlyList<StoryTrap>? Traps,
    IReadOnlyDictionary<string, StoryFeed>? Feeds)
{
    public static StoryDay Load(int day)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Features", "Digests", "Fixtures", "SameStory", $"day{day}.json");
        return JsonSerializer.Deserialize<StoryDay>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
    }

    /// <summary>The same text for two articles means they are one story; an article of no group is a story of its own.</summary>
    public IReadOnlyDictionary<string, string> Stories()
    {
        var stories = Articles.ToDictionary(a => a.Id, a => a.Id, StringComparer.Ordinal);
        var groups = Events.Select(e => (Name: e.Key, Ids: e.Value))
            .Concat((Repeats ?? new Dictionary<string, string[]>()).Select(r => (Name: r.Key + " again", Ids: r.Value)))
            .Concat((Updates ?? new Dictionary<string, StoryUpdate>()).Select(u => (Name: u.Key + " news", u.Value.Ids)));
        foreach (var (name, ids) in groups)
        {
            foreach (var id in ids)
            {
                // An id that is no article, or is in two groups, is a mistake in the file.
                stories[id] = stories[id] == id ? name : throw new InvalidDataException($"{id} is in two groups.");
            }
        }

        return stories;
    }
}

internal sealed record StoryArticle(string Id, string Feed, int HoursAgo, string Title, string Url, string Summary);

internal sealed record StoryUpdate(string What, string[] Ids);

internal sealed record StoryTrap(string[] Ids, string Why);

internal sealed record StoryFeed(string Title, string Url);
