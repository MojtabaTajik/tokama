using System.Text;
using System.Text.Json;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Saves;

/// <summary>
/// A request that passed validation, cleaned and cut: what is stored. Everything in it came from outside and stays
/// untrusted. Characters are Unicode code points. <c>Text</c> is null when the page has too little to keep.
/// </summary>
internal sealed record SaveContent(
    string Url, string CanonicalUrl, string Title, SaveKind Kind, short ReadMinutes, bool Truncated, string? Text, string? Segments)
{
    private const int _urlLimit = 2048;
    private const int _titleLimit = 300;
    private const int _textLimit = 100_000;
    // An hour and a half of talk is about 120,000 characters.
    private const int _episodeTextLimit = 150_000;
    private const int _feedLimit = 3;
    public const int TextMinimum = 200;
    private const int _segmentLimit = 5000;
    private const int _segmentTextLimit = 1000;
    private const int _secondsLimit = 86_400;

    /// <summary>Null when the request breaks a rule.</summary>
    public static SaveContent? From(SaveRequest request)
    {
        SaveKind kind;
        switch (request.Kind)
        {
            case "page":
                kind = SaveKind.Page;
                break;
            case "video":
                kind = SaveKind.Video;
                break;
            default:
                return null;
        }

        if (Address(request.Url) is not { } page)
        {
            return null;
        }

        // Whether the end is missing is read from the text as it arrived, in the extension's unit (UTF-16): it cuts at
        // exactly the cap, and cleaning removes white space, so a cut page cleans to less. Cleaning never adds text, so
        // this also covers every text that the server cuts.
        if (kind == SaveKind.Video)
        {
            var segments = request.Segments ?? [];
            return Valid(segments)
                ? Spoken(page, page.Canonical, request.Title, kind, _textLimit, segments!, Length(segments!))
                : null;
        }

        var text = Clean(request.Text, int.MaxValue);
        var minutes = ReadingTime.Minutes(text);
        return Of(page, page.Canonical, request.Title, kind, _textLimit, request.Text?.Length ?? 0, text, minutes, []);
    }

    /// <summary>
    /// An episode with these segments, which are the request's own or a ready transcript's. Null when the request breaks
    /// a rule. Its canonical address is the sound's.
    /// </summary>
    public static SaveContent? Episode(EpisodeRequest request, IReadOnlyList<SaveSegment?> segments) =>
        Address(request.Url) is { } page && Address(request.Sound) is { } sound
        && request.Duration is null or >= 0 and <= _secondsLimit
        && request.Feeds is not { Count: > _feedLimit }
        && Valid(segments)
            ? Spoken(page, sound.Canonical, request.Title, SaveKind.Episode, _episodeTextLimit, segments!, request.Duration)
            : null;

    // A video's length is where its last segment starts; an episode's is what the page says, when it says one.
    private static SaveContent Spoken(
        PageAddress page, string canonical, string? title, SaveKind kind, int limit, IReadOnlyList<SaveSegment> segments, int? seconds)
    {
        List<(int Offset, int Seconds)> starts = [];
        var received = string.Join(' ', segments.Select(s => s.Text)).Length;
        var text = Join(segments, starts);
        var length = seconds is > 0 ? seconds.Value : segments.Count == 0 ? 0 : segments[^1].T!.Value;
        return Of(page, canonical, title, kind, limit, received, text, (int)DivideUp(length, 60), starts);
    }

    private static int? Length(IReadOnlyList<SaveSegment> segments) => segments.Count == 0 ? 0 : segments[^1].T;

    private static bool Valid(IReadOnlyList<SaveSegment?> segments) =>
        segments.Count <= _segmentLimit
        && segments.All(s => s is { T: >= 0 and <= _secondsLimit, Text: not null } && PlainText.Length(s.Text) <= _segmentTextLimit);

    private static SaveContent Of(
        PageAddress page, string canonical, string? sentTitle, SaveKind kind, int limit, int received, string text, int minutes,
        List<(int Offset, int Seconds)> starts)
    {
        var title = Clean(sentTitle, _titleLimit);
        if (title.Length == 0)
        {
            title = PlainText.Take(page.Host, _titleLimit);
        }

        // Whether the end is missing is read from the text as it arrived, in the extension's unit (UTF-16): it cuts at
        // exactly the cap, and cleaning removes white space, so a cut page cleans to less. Cleaning never adds text, so
        // this also covers every text that the server cuts.
        text = PlainText.Take(text, limit);
        var kept = PlainText.Length(text) >= TextMinimum;
        return new SaveContent(
            page.Url, canonical, title, kind, (short)(kept ? minutes : 0), received >= limit,
            kept ? text : null,
            kept && kind != SaveKind.Page
                ? JsonSerializer.Serialize(starts.Where(s => s.Offset < limit).Select(s => new[] { s.Offset, s.Seconds }))
                : null);
    }

    /// <summary>An address that can be stored, or null.</summary>
    public static PageAddress? Address(string? text)
    {
        if (text is not { Length: <= _urlLimit }
            || !Shared.Text.CanonicalUrl.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0
            || !Shared.Text.CanonicalUrl.CanWriteBack(uri))
        {
            return null;
        }

        // Both stored forms are escaped, so they can be longer than what was sent. The canonical one is indexed.
        var url = uri.AbsoluteUri;
        var canonical = ItemUrl.Canonical(uri)!;
        return url.Length > _urlLimit || canonical.Length > _urlLimit ? null : new PageAddress(url, canonical, uri.Host);
    }

    /// <summary>The segment texts joined by one space; <paramref name="starts"/> gets where each one begins.</summary>
    private static string Join(IEnumerable<SaveSegment> segments, List<(int Offset, int Seconds)> starts)
    {
        var joined = new StringBuilder();
        var length = 0;
        foreach (var segment in segments)
        {
            var text = Clean(segment.Text, int.MaxValue);
            if (text.Length == 0)
            {
                continue;
            }

            if (joined.Length > 0)
            {
                joined.Append(' ');
                length++;
            }

            starts.Add((length, segment.T!.Value));
            joined.Append(text);
            length += PlainText.Length(text);
        }

        return joined.ToString();
    }

    // The cleaning of feed text.
    private static string Clean(string? text, int limit) => DbText.Clean(HtmlText.CleanText(text, limit))!;

    private static long DivideUp(long value, long by) => (value + by - 1) / by;
}

internal sealed record PageAddress(string Url, string Canonical, string Host);
