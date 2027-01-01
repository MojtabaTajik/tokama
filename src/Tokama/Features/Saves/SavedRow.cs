using System.Text.Json;
using Tokama.Features.Saves.DigestNote;
using Tokama.Shared.Books;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Saves;

/// <summary>One save with its note. It carries no saved text: only an episode's transcript has a page of its own.</summary>
public sealed record SavedRow(
    long Id, string Url, string Title, SaveKind Kind, short ReadMinutes, bool Truncated, bool HasText, SavedNote? Note)
{
    /// <summary>Said instead of "Summary being written" while the limit of a day holds the note back.</summary>
    public string? Waiting { get; init; }

    /// <summary>The book this save went into. Only the two lists ask for it.</summary>
    public SaveBook? Book { get; init; }

    /// <summary>The address, only when it is http or https: nothing else becomes a link.</summary>
    public Uri? Link =>
        Uri.TryCreate(Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;

    public bool CanRetry => Note is { Status: SaveNoteStatus.Failed, Retries: < SavedLibrary.MaxRetries } && HasText;

    public bool IsEpisode => Kind == SaveKind.Episode;

    /// <summary>The length as the lists say it; empty for a save without one.</summary>
    public string Length => ReadMinutes <= 0 ? "" : Kind switch
    {
        SaveKind.Video => $"{LengthText.Played(ReadMinutes)} video",
        SaveKind.Episode => $"{LengthText.Played(ReadMinutes)} listen",
        _ => FormattableString.Invariant($"{ReadMinutes} min read"),
    };

    /// <summary>What its quotes are from.</summary>
    public string Source => Kind switch
    {
        SaveKind.Video => "video\u2019s captions",
        SaveKind.Episode => "episode\u2019s transcript",
        _ => "article",
    };

    /// <summary>The points of a written note, each quote without marks of its own.</summary>
    public IReadOnlyList<SavePoint> Points() =>
        Note?.Points is { } json
            ? [.. JsonSerializer.Deserialize<SavePoint[]>(json)!.Select(p => p with { Quote = QuoteMarks.Unquoted(p.Quote) })]
            : [];
}

/// <summary>The parts of <c>save_digest_notes</c> a page shows. Every string is the model's: the views encode it.</summary>
public sealed record SavedNote(
    SaveNoteStatus Status, string? ErrorKind, string? Summary, string? Points, SaveVerdict? Verdict, string? Why, short Retries,
    DateTimeOffset? LockedUntil);
