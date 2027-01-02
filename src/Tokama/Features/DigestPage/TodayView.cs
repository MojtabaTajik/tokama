using Tokama.Shared.Data.Entities;

namespace Tokama.Features.DigestPage;

public enum TodayState
{
    NoDigest,
    Running,
    Skipped,
    Failed,
    NoPicks,
    Picks,
}

/// <summary>What the page shows. Every string is plain text: the views encode it, and no code builds markup.</summary>
public sealed record TodayView
{
    public required TodayState State { get; init; }

    /// <summary>The newest run made no digest, so the page keeps the one before it.</summary>
    public RunNotice? RunNotice { get; init; }

    public DigestHead? Head { get; init; }

    /// <summary>The empty state of every state but <see cref="TodayState.Picks"/>.</summary>
    public StateCopy? Copy { get; init; }

    public FeedNotice? Feeds { get; init; }

    /// <summary>Empty when there would be fewer than two tabs.</summary>
    public IReadOnlyList<RailTab> Rail { get; init; } = [];

    public IReadOnlyList<PickCard> Picks { get; init; } = [];

    public IReadOnlyList<EarlierRow> Earlier { get; init; } = [];

    public IReadOnlyList<ReadRow> Read { get; init; } = [];

    public NotPickedList? NotPicked { get; init; }

    /// <summary>What was read and picked. Null on a digest without picks: its own words say it.</summary>
    public string? Summary { get; init; }

    /// <summary>The line after the last pick.</summary>
    public string? EndSentence { get; init; }

    /// <summary>The picks that "Worth it" puts in the reader's next book; none while the book is off.</summary>
    public IReadOnlySet<long> NextBook { get; init; } = new HashSet<long>();

    public string? RunNowSince { get; init; }

    /// <summary>A Run now that no worker has taken for a while.</summary>
    public bool RunNowWaiting { get; init; }

    public string? WaitText { get; init; }

    /// <summary>Some feature drives the feedback buttons. Without one the page renders none.</summary>
    public bool Feedback { get; init; }
}

/// <param name="Date">The day the digest finished: the title of the page.</param>
/// <param name="Time">The time it finished: a day can have more than one digest.</param>
/// <param name="Headline">Null on a digest without picks, or when the model gave none.</param>
/// <param name="LeftOut">Null when nothing was dropped.</param>
public sealed record DigestHead(string Date, string Time, string? Headline, LeftOut? LeftOut);

/// <param name="Kind">The kind of the notice.</param>
/// <param name="Copy">The same words the full-page state would use.</param>
public sealed record RunNotice(string Kind, StateCopy Copy);

public sealed record LeftOut(int InWindow, int Considered, int Dropped);

public sealed record FeedNotice(int Count, string? OnlyName);

/// <param name="Key">The element ids and the address hash.</param>
/// <param name="Label">The words on the tab.</param>
/// <param name="Unread">How many picks behind it are unread. Null shows no number.</param>
/// <param name="Empty">A topic without a pick.</param>
/// <param name="Section">One of Earlier, Read and Not picked: on a wide window these are links in the side bar.</param>
public sealed record RailTab(string Key, string Label, int? Unread = null, bool Empty = false, bool Section = false);

/// <param name="Label">The words on the tag.</param>
/// <param name="Colour">1 to 6, the topic's own colour on the page; 0 is grey.</param>
public sealed record TopicTag(string Label, int Colour);

public sealed record PickCard(
    long PickId,
    string TabKey,
    TopicTag? Topic,
    bool Urgent,
    bool Update,
    string Title,
    string? Href,
    string Source,
    DateTimeOffset PublishedAt,
    string Published,
    PickText Text,
    PickRating? Rating,
    RatingReason? Reason,
    bool Read)
{
    /// <summary>The address of the source's icon; null shows its letter.</summary>
    public string? IconSrc { get; init; }

    /// <summary>The other sources of the story, for the line on the card: each once, and not the pick's own.</summary>
    public IReadOnlyList<string> AlsoSources =>
        [.. Text.Also.Select(a => a.Source ?? TodayQuery.Host(a.Href ?? "")).OfType<string>().Where(s => s != Source).Distinct()];
}

/// <summary>What a pick says and why it was picked, as the side panel shows it. All of it is kept with the pick.</summary>
/// <param name="Matched">The interest it matched. Null when it is outside the reader's interests.</param>
public sealed record PickText(string Summary, string Why, IReadOnlyList<string> Quotes, string? Matched, IReadOnlyList<AlsoLink> Also);

/// <summary>Another article on a pick's story.</summary>
/// <param name="Source">Its feed's name; null when it has none.</param>
/// <param name="Title">The article's title, or its host when it has none.</param>
public sealed record AlsoLink(string? Source, string Title, string? Href);

/// <param name="Pick">The pick.</param>
/// <param name="Day">The day of its digest.</param>
public sealed record EarlierRow(PickCard Pick, string Day);

public sealed record ReadRow(long PickId, string Title, string? Href, string Source, string State, bool WorthIt)
{
    public string? IconSrc { get; init; }
}

public sealed record NotPickedList(long DigestId, IReadOnlyList<MissRow> Close, IReadOnlyList<MissRow> Rest)
{
    public int Count => Close.Count + Rest.Count;
}

public sealed record MissRow(long ItemId, string Title, string? Href, string? Source, bool Missed);
