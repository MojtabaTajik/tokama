using System.Globalization;
using Tokama.Shared.Ai;

namespace Tokama.Features.Digests.Ranking;

/// <summary>An item as it goes into the prompt: already selected and already cut.</summary>
/// <param name="Key">The caller's own id for the item. It is never sent to the model.</param>
public sealed record RankingItem(
    string Key, string Title, string Source, DateTimeOffset? Published, string Summary, string? Author);

/// <summary>
/// A pick of an earlier digest. <paramref name="Host"/> is empty when the pick has no URL, and <paramref name="Summary"/>,
/// the start of what the digest said, is null when it said nothing.
/// </summary>
public sealed record RecentPick(DateOnly Date, string Tab, string Host, string Title, string? Summary = null);

/// <summary>A pick the reader marked as not interested. <paramref name="Reason"/> is <c>off-topic</c> or <c>shallow</c>.</summary>
public sealed record NotInterestedPick(string Title, string Reason, string? Summary);

/// <summary>
/// An article the reader liked or saved. <paramref name="Topic"/> is what a pick matched; <paramref name="Summary"/> is the
/// pick's summary, a saved page's summary or first lines, or the first lines of an item that was not picked.
/// </summary>
public sealed record LikedArticle(string Title, string? Topic, string? Summary);

/// <summary>
/// Everything one digest sends to the model. <paramref name="Items"/> are in send order. <paramref name="Liked"/> is a weak
/// hint: see <see cref="WithLessFeedback"/> for what a prompt that is too long leaves out.
/// </summary>
public sealed record RankingInput(
    DateOnly Today,
    string Interests,
    IReadOnlyList<RecentPick> RecentPicks,
    IReadOnlyList<NotInterestedPick> NotInterested,
    IReadOnlyList<LikedArticle> Liked,
    IReadOnlyList<RankingItem> Items)
{
    /// <summary>The item with prompt id <c>"1"</c> to <c>"n"</c>; null for anything else.</summary>
    public RankingItem? Find(string promptId) =>
        int.TryParse(promptId, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && n >= 1 && n <= Items.Count && PromptId(n - 1) == promptId
            ? Items[n - 1]
            : null;

    /// <summary>
    /// What the prompt will measure by <see cref="PromptText.WireLength"/>, counted on the texts that go into it and
    /// without building it: building an oversized prompt is what costs the memory. A little under the real length (no
    /// keys, and an escaped character is escaped once more), so the check on the built prompt stays.
    /// </summary>
    internal long WireEstimate()
    {
        long length = Wire(DigestPrompt.System) + Wire(Interests);
        foreach (var item in Items)
        {
            length += Wire(item.Title) + Wire(item.Source) + Wire(item.Author) + Wire(item.Summary);
        }

        foreach (var pick in RecentPicks)
        {
            length += Wire(pick.Title) + Wire(pick.Tab) + Wire(pick.Host) + Wire(pick.Summary);
        }

        foreach (var pick in NotInterested)
        {
            length += Wire(pick.Title) + Wire(pick.Summary);
        }

        foreach (var article in Liked)
        {
            length += Wire(article.Title) + Wire(article.Topic) + Wire(article.Summary);
        }

        return length;

        static int Wire(string? text) => text is null ? 0 : PromptText.WireLength(text);
    }

    /// <summary>
    /// The same input one step shorter, for a prompt that is too long: first without the liked articles, then without the
    /// summaries of "not interested". Null when neither is left.
    /// </summary>
    internal RankingInput? WithLessFeedback() =>
        Liked.Count > 0 ? this with { Liked = [] }
        : NotInterested.Any(p => p.Summary is not null)
            ? this with { NotInterested = [.. NotInterested.Select(p => p with { Summary = null })] }
            : null;

    /// <summary>The id the model sees for the item at <paramref name="index"/>: its position, counted from 1.</summary>
    internal static string PromptId(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);
}
