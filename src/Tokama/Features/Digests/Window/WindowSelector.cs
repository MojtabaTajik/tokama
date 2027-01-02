using System.Globalization;
using System.Text;
using Tokama.Shared.Ai;
using Tokama.Shared.Text;

namespace Tokama.Features.Digests.Window;

/// <summary>An item of the window, as much of it as the selection needs.</summary>
/// <param name="Judgeable">The cleaned text is long enough to judge: not a title-only item.</param>
/// <param name="PublishedAt">Null when the feed gave no time.</param>
public sealed record WindowCandidate(
    long Id, long FeedId, string Title, string? CanonicalUrl, DateTimeOffset FirstSeenAt, bool Judgeable, DateTimeOffset? PublishedAt);

/// <summary>The limits of one digest (<c>Digests:Caps</c>).</summary>
public sealed record WindowCaps
{
    public int MaxItems { get; set; } = 400;

    public int MaxPerFeed { get; set; } = 25;

    public int ExcerptChars { get; set; } = Excerpt.MaxChars;

    public int ExcerptMinChars { get; set; } = 400;

    public int ExcerptBudgetChars { get; set; } = 250_000;

    public int MinJudgeableChars { get; set; } = 80;
}

/// <param name="Items">The items to send, in send order.</param>
/// <param name="ItemsInWindow">After de-duplication, before the caps.</param>
/// <param name="ExcerptChars">The most characters of text each item gets.</param>
/// <param name="Copies">The ids of the items left out as copies, by the id of the item that stands for them.</param>
public sealed record WindowSelection(
    IReadOnlyList<WindowCandidate> Items, int ItemsInWindow, int ItemsDropped, int ExcerptChars,
    IReadOnlyDictionary<long, List<long>> Copies);

/// <summary>
/// Picks the items one digest sends to the model and how much of each. Pure: the same candidates in any order give the
/// same selection. Only <c>first_seen_at</c> orders items, never the publisher's own date, which only says whether two
/// articles under one title can be one event; the store also reads it to leave out backlog.
/// </summary>
public static class WindowSelector
{
    /// <summary>Room left in the model's context for the system prompt, the interests and the other blocks.</summary>
    public const int ReserveTokens = 20_000;

    private static readonly TimeSpan _sameTitle = TimeSpan.FromHours(48);
    private const int _minTitleWords = 4;
    private const int _charsPerToken = 2;

    /// <param name="excerptCap">An upper bound on the excerpt, used when a smaller selection must not grow it again.</param>
    public static WindowSelection Select(
        IReadOnlyList<WindowCandidate> candidates, WindowCaps caps, AiModel model, int? excerptCap = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(caps);
        ArgumentNullException.ThrowIfNull(model);

        var (unique, copies) = Deduplicate(Newest(candidates));
        var capped = Newest(unique.GroupBy(c => c.FeedId).SelectMany(feed => feed.Take(caps.MaxPerFeed)));

        var budget = (int)Math.Clamp(
            ((long)model.ContextTokens - model.MaxOutputTokens - ReserveTokens) * _charsPerToken, 0, caps.ExcerptBudgetChars);
        var selected = FairShare(capped, caps.MaxItems);
        if ((long)selected.Count * caps.ExcerptMinChars > budget)
        {
            // Fewer items, so that each still gets the smallest useful excerpt.
            selected = FairShare(capped, budget / caps.ExcerptMinChars);
        }

        var excerpt = selected.Count == 0
            ? 0
            : Math.Max(caps.ExcerptMinChars, Math.Min(caps.ExcerptChars, budget / selected.Count));
        return new WindowSelection(
            selected, unique.Count, unique.Count - selected.Count, Math.Min(excerpt, excerptCap ?? excerpt), copies);
    }

    // The id ascends on purpose: the items of one fetch share first_seen_at and are inserted newest first, so the lowest
    // ids are the newest entries.
    private static List<WindowCandidate> Newest(IEnumerable<WindowCandidate> items) =>
        [.. items.OrderByDescending(c => c.FirstSeenAt).ThenBy(c => c.Id)];

    private static (List<WindowCandidate> Kept, Dictionary<long, List<long>> Copies) Deduplicate(
        List<WindowCandidate> newestFirst)
    {
        var urls = new Dictionary<string, long>(StringComparer.Ordinal);
        var titles = new Dictionary<string, List<WindowCandidate>>(StringComparer.Ordinal);
        var kept = new List<WindowCandidate>();
        var copies = new Dictionary<long, List<long>>();

        // A copy with enough text to judge stands for the story, also when a bare one arrived later. The sort is stable.
        foreach (var item in newestFirst.OrderByDescending(c => c.Judgeable))
        {
            var title = TitleKey(item.Title);
            // One address is one article. One title is one event only close in time, and it is the item that stands for the
            // story that counts: a chain of articles must not join what lies far apart.
            long? standing = item.CanonicalUrl is not null && urls.TryGetValue(item.CanonicalUrl, out var sameUrl)
                ? sameUrl
                : titles.GetValueOrDefault(title)?.FirstOrDefault(k => PublishedClose(k.PublishedAt, item.PublishedAt))?.Id;
            if (standing is { } first)
            {
                if (!copies.TryGetValue(first, out var of))
                {
                    copies.Add(first, of = []);
                }

                of.Add(item.Id);
                continue;
            }

            if (item.CanonicalUrl is not null)
            {
                urls.Add(item.CanonicalUrl, item.Id);
            }

            if (title.Length > 0)
            {
                if (!titles.TryGetValue(title, out var under))
                {
                    titles.Add(title, under = []);
                }

                under.Add(item);
            }

            kept.Add(item);
        }

        return (Newest(kept), copies);
    }

    /// <summary>
    /// Both published within 48 hours, so one title can mean one event: a general title names another event a few days
    /// later, and a column has the same title every week. Never for an unknown time.
    /// </summary>
    internal static bool PublishedClose(DateTimeOffset? one, DateTimeOffset? other) => (one - other)?.Duration() <= _sameTitle;

    /// <summary>
    /// Lower case, without punctuation, single spaces. Empty for a title of fewer than 4 words ("Weekly update"): such
    /// a title is too generic to name a story. Combining marks stay, or a Hindi or Thai word would fall apart.
    /// </summary>
    internal static string TitleKey(string title)
    {
        var sb = new StringBuilder(title.Length);
        foreach (var rune in title.ToLowerInvariant().EnumerateRunes())
        {
            var keep = Rune.IsLetterOrDigit(rune)
                || rune.Value == '_'
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
            sb.Append(keep ? rune.ToString() : " ");
        }

        var key = PlainText.CollapseSpace(sb.ToString());
        return key.Split(' ').Length < _minTitleWords ? "" : key;
    }

    /// <summary>
    /// At most <paramref name="max"/> items: judgeable ones first, and within each tier one item of every feed in turn,
    /// so a noisy feed cannot push a quiet one out. The result keeps the order of <paramref name="newestFirst"/>.
    /// </summary>
    private static List<WindowCandidate> FairShare(List<WindowCandidate> newestFirst, int max)
    {
        if (newestFirst.Count <= max)
        {
            return newestFirst;
        }

        var chosen = newestFirst
            .GroupBy(c => c.Judgeable)
            .OrderByDescending(tier => tier.Key)
            .SelectMany(tier => tier
                .GroupBy(c => c.FeedId)
                .OrderByDescending(feed => feed.First().FirstSeenAt) // the feed with the newest item first
                .ThenBy(feed => feed.Key)
                .SelectMany(feed => feed.Select((item, round) => (Item: item, Round: round)))
                .OrderBy(x => x.Round) // a stable sort: each round keeps the feed order
                .Select(x => x.Item))
            .Take(max)
            .Select(c => c.Id)
            .ToHashSet();
        return [.. newestFirst.Where(c => chosen.Contains(c.Id))];
    }
}
