namespace Tokama.Shared.Feeds;

/// <summary>
/// One feed entry. <c>Title</c> and <c>Author</c> are plain text already. The content and summary fields are raw: the
/// <c>*Html</c> ones hold markup for <c>HtmlText.HtmlToText</c>, the <c>*Text</c> ones plain text for <c>HtmlText.CleanText</c>.
/// </summary>
/// <param name="Id">The entry id or guid, as written.</param>
/// <param name="Link">Absolute http or https with a host, or null.</param>
/// <param name="Published">UTC, or null when missing or unreadable.</param>
/// <param name="Updated">UTC, or null when missing or unreadable.</param>
/// <param name="Sound">The enclosure of a podcast entry: absolute http or https, or null. Nothing fetches it.</param>
/// <param name="Transcripts">The entry's <c>podcast:transcript</c> files, or null.</param>
public sealed record ParsedEntry(
    string? Id,
    Uri? Link,
    string Title,
    string? Author,
    string? ContentHtml,
    string? ContentText,
    string? SummaryHtml,
    string? SummaryText,
    DateTimeOffset? Published,
    DateTimeOffset? Updated,
    Uri? Sound = null,
    IReadOnlyList<ParsedTranscript>? Transcripts = null);

/// <param name="Type">The media type as the feed writes it, trimmed and lower case.</param>
public sealed record ParsedTranscript(Uri Url, string Type);
