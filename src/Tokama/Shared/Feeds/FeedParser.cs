using System.Runtime.InteropServices;
using System.ServiceModel.Syndication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Tokama.Shared.Text;

namespace Tokama.Shared.Feeds;

/// <summary>
/// Reads RSS 0.9x/2.0, RSS 1.0 (RDF), Atom 1.0 and JSON Feed 1.0/1.1 from bytes. No I/O. The bytes decide the format; the
/// Content-Type is used only for its charset. Feed text is untrusted: nothing here fetches, expands or resolves anything
/// (<see cref="DtdProcessing.Ignore"/>, no <see cref="XmlResolver"/>), and the input is bounded in size, depth, namespaces,
/// base addresses, attributes and entries.
/// </summary>
public static partial class FeedParser
{
    /// <summary>Entries read from one document. Later ones are dropped.</summary>
    public const int MaxEntries = 5_000;

    internal const int TitleLimit = 300;
    internal const int AuthorLimit = 100;

    // No real feed nests elements this deep. Reading an element's inner XML as one string (an RSS item's description,
    // content:encoded or dc:creator, Atom extensions) costs time quadratic in the depth, so without the limit a body of a
    // few MB holds the single fetch worker for minutes. The runtime itself does not overflow its stack on this input.
    private const int _maxXmlDepth = 200;

    // Syndication copies the elements it does not know. For each element the copy searches the namespace declarations in
    // scope and writes its namespace address again where the copy has not declared it yet, so both are bounded: the time of
    // many declarations times many elements, and the memory of one long address times many elements. A real feed
    // declares about a dozen namespaces.
    private const int _maxNamespacesInScope = 64;
    private const long _maxNamespaceCharacters = 5_000_000; // written escaped, up to six characters for one

    // Every element that has its own xml:base, and every relative link, makes a new copy of the address that results from
    // all the bases around it, so the length in scope is summed over all elements. The reader and the copies take memory
    // for each attribute of an element.
    private const long _maxBaseCharacters = 5_000_000;
    private const int _maxAttributes = 1_000;

    private const string _podcastNamespace = "https://podcastindex.org/namespace/1.0";
    private const int _maxTranscripts = 10; // one per language and format; more is not a podcast
    private const string _xmlnsNamespace = "http://www.w3.org/2000/xmlns/";
    private const string _xmlNamespace = "http://www.w3.org/XML/1998/namespace";
    private const string _atomNamespace = "http://www.w3.org/2005/Atom";
    private const string _rdfNamespace = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private const string _contentNamespace = "http://purl.org/rss/1.0/modules/content/";
    private const string _dublinCoreNamespace = "http://purl.org/dc/elements/1.1/";

    // Windows code pages (windows-1252 and the like) are not built in. The provider is part of the shared framework.
    private static readonly bool _codePages = RegisterCodePages();

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static ReadOnlySpan<byte> Utf16LeBom => [0xFF, 0xFE];

    private static ReadOnlySpan<byte> Utf16BeBom => [0xFE, 0xFF];

    /// <returns>The feed, or null when the bytes are not a feed or are malformed.</returns>
    public static ParsedFeed? Parse(ReadOnlyMemory<byte> body, string? contentType, Uri? baseUrl)
    {
        _ = _codePages;
        var span = body.Span;
        var bom = span.StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        var utf16 = span.StartsWith(Utf16LeBom) || span.StartsWith(Utf16BeBom);
        var first = bom;
        while (first < span.Length && span[first] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            first++;
        }

        if (first >= span.Length)
        {
            return null;
        }

        try
        {
            if (!utf16 && span[first] == (byte)'{')
            {
                return JsonFeedReader.Read(body[bom..], baseUrl);
            }

            if (!utf16 && span[first] != (byte)'<')
            {
                return null;
            }

            var attempt = ParseXml(body, contentType, baseUrl);
            if (attempt.Done || utf16)
            {
                return attempt.Feed;
            }

            // Last try: HTML entity names such as &nbsp; that XML does not define.
            return HtmlEntities.ToNumeric(span) is { } rewritten ? ParseXml(rewritten, contentType, baseUrl).Feed : null;
        }
        catch (Exception e) when (e is XmlException or JsonException or FormatException or ArgumentException
                                      or InvalidOperationException or OverflowException)
        {
            // FormatException includes UriFormatException; ArgumentException includes DecoderFallbackException.
            return null;
        }
    }

    private static (ParsedFeed? Feed, bool Done) ParseXml(ReadOnlyMemory<byte> body, string? contentType, Uri? baseUrl)
    {
        var settings = Settings();
        // A: the reader's own rules: BOM, then the declared encoding.
        // B: strict UTF-8, whatever the document declares (an XmlReader over text ignores the declaration).
        // C: the charset of the Content-Type, when it names another encoding.
        // A wrong label that names a real encoding (UTF-8 bytes declared as ISO-8859-1) decodes without an error and gives
        // mojibake. That is not detected.
        var readers = new List<Func<XmlReader>> { () => XmlReader.Create(AsStream(body), settings) };
        var charset = Charset(contentType);
        var withoutBom = body.Span.StartsWith(Utf8Bom) ? body[Utf8Bom.Length..] : body;
        readers.Add(() => XmlReader.Create(new StringReader(_strictUtf8.GetString(withoutBom.Span)), settings));
        if (charset is not null)
        {
            readers.Add(() => XmlReader.Create(new StringReader(charset.GetString(withoutBom.Span)), settings));
        }

        foreach (var create in readers)
        {
            try
            {
                return ReadXml(create, baseUrl);
            }
            catch (Exception e) when (e is XmlException or ArgumentException or InvalidOperationException)
            {
                // Try the next way to decode the bytes.
            }
        }

        return (null, false);
    }

    private static XmlReaderSettings Settings() => new()
    {
        DtdProcessing = DtdProcessing.Ignore, // never expands or fetches an entity, and still accepts the RSS 0.91 DOCTYPE
        XmlResolver = null,
        MaxCharactersInDocument = 20_000_000,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = true,
    };

    private static (ParsedFeed? Feed, bool Done) ReadXml(Func<XmlReader> create, Uri? baseUrl)
    {
        using (var probe = create())
        {
            if (!WithinLimits(probe))
            {
                return (null, true);
            }
        }

        using var reader = create();
        reader.MoveToContent();
        if (reader.NodeType != XmlNodeType.Element)
        {
            return (null, true);
        }

        ParsedFeed? feed = (reader.NamespaceURI, reader.LocalName) switch
        {
            ("", "rss") => FromSyndication(new CappedRss20FeedFormatter(), AsVersion20(reader), FeedFormat.Rss20, baseUrl),
            (_rdfNamespace, "RDF") => Rss10Reader.Read(reader, baseUrl),
            (_atomNamespace, "feed") => FromSyndication(new CappedAtom10FeedFormatter(), reader, FeedFormat.Atom10, baseUrl),
            _ => null,
        };
        return (feed, true);
    }

    /// <summary>
    /// Syndication reads only <c>version="2.0"</c>. RSS 0.91, 0.92 and the like have the same shape, so the same document
    /// is read again with that one attribute changed. Other documents are returned as they are.
    /// </summary>
    private static XmlReader AsVersion20(XmlReader reader)
    {
        if (reader.GetAttribute("version") == "2.0")
        {
            return reader;
        }

        var copy = new StringWriter();
        using (var writer = XmlWriter.Create(copy, new XmlWriterSettings { OmitXmlDeclaration = true }))
        {
            writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
            writer.WriteAttributeString("version", "2.0");
            var empty = reader.IsEmptyElement;
            if (reader.MoveToFirstAttribute())
            {
                do
                {
                    if (reader.NamespaceURI.Length > 0 || reader.LocalName != "version")
                    {
                        writer.WriteAttributeString(reader.Prefix, reader.LocalName, reader.NamespaceURI, reader.Value);
                    }
                }
                while (reader.MoveToNextAttribute());
                reader.MoveToElement();
            }

            if (!empty)
            {
                reader.Read();
                while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
                {
                    writer.WriteNode(reader, true);
                }
            }

            writer.WriteEndElement();
        }

        return XmlReader.Create(new StringReader(copy.ToString()), Settings());
    }

    /// <summary>
    /// Reads the whole document before anything is built from it: false when it nests too deep, an element has too many
    /// attributes, too many namespace declarations are in scope, or the elements carry too many characters of namespace
    /// addresses or of the <c>xml:base</c> addresses in scope.
    /// </summary>
    private static bool WithinLimits(XmlReader reader)
    {
        // The declarations and the length of the bases in scope after each open element. No name is kept.
        Span<int> inScope = stackalloc int[_maxXmlDepth + 1];
        Span<int> baseInScope = stackalloc int[_maxXmlDepth + 1];
        var characters = 0L;
        var baseCharacters = 0L;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            var depth = reader.Depth;
            if (depth > _maxXmlDepth || reader.AttributeCount > _maxAttributes)
            {
                return false;
            }

            var declared = depth == 0 ? 0 : inScope[depth - 1];
            var baseLength = depth == 0 ? 0 : baseInScope[depth - 1];
            characters += reader.NamespaceURI.Length;
            while (reader.MoveToNextAttribute())
            {
                characters += reader.NamespaceURI.Length;
                if (reader.NamespaceURI == _xmlnsNamespace)
                {
                    declared++;
                }
                else if (reader.LocalName == "base" && reader.NamespaceURI == _xmlNamespace)
                {
                    baseLength += reader.Value.Length;
                }
            }

            baseCharacters += baseLength;

            if (declared > _maxNamespacesInScope || characters > _maxNamespaceCharacters || baseCharacters > _maxBaseCharacters)
            {
                return false;
            }

            inScope[depth] = declared;
            baseInScope[depth] = baseLength;
        }

        return true;
    }

    private static ParsedFeed FromSyndication(SyndicationFeedFormatter formatter, XmlReader reader, FeedFormat format, Uri? baseUrl)
    {
        // Syndication throws and fails the whole feed when a date or an address does not parse. Neither may do that.
        formatter.DateTimeParser = TryParseDate;
        formatter.UriParser = TryParseUri;
        formatter.ReadFrom(reader);
        var feed = formatter.Feed;

        var atom = format == FeedFormat.Atom10;
        var title = Title(feed.Title, atom, TitleLimit);
        var site = Alternate(feed.Links, baseUrl);
        var entries = feed.Items.Select(item => Entry(item, atom, baseUrl)).ToList();
        return new ParsedFeed(format, title.Length == 0 ? null : title, site, entries);
    }

    private static ParsedEntry Entry(SyndicationItem item, bool atom, Uri? baseUrl)
    {
        string? author;
        string? contentHtml = null, contentText = null, summaryHtml = null, summaryText = null;
        if (atom)
        {
            author = item.Authors.FirstOrDefault()?.Name;
            if (item.Content is TextSyndicationContent content)
            {
                (content.Type is "html" or "xhtml" ? ref contentHtml : ref contentText) = content.Text;
            }

            if (item.Summary is { } summary)
            {
                (summary.Type is "html" or "xhtml" ? ref summaryHtml : ref summaryText) = summary.Text;
            }
        }
        else
        {
            var person = item.Authors.FirstOrDefault();
            author = Extension(item, "creator", _dublinCoreNamespace) ?? person?.Email ?? person?.Name;
            contentHtml = Extension(item, "encoded", _contentNamespace);
            summaryHtml = item.Summary?.Text; // RSS description is HTML
        }

        var published = Known(item.PublishDate);
        if (published is null && !atom)
        {
            published = FeedDates.TryParse(Extension(item, "date", _dublinCoreNamespace), out var dc) ? dc : null;
        }

        var cleanAuthor = HtmlText.HtmlToText(author, AuthorLimit);
        return new ParsedEntry(
            Id: item.Id,
            Link: Alternate(item.Links, baseUrl),
            Title: Title(item.Title, atom, TitleLimit),
            Author: cleanAuthor.Length == 0 ? null : cleanAuthor,
            ContentHtml: contentHtml,
            ContentText: contentText,
            SummaryHtml: summaryHtml,
            SummaryText: summaryText,
            Published: published,
            Updated: Known(item.LastUpdatedTime),
            Sound: Sound(item.Links, baseUrl),
            Transcripts: Transcripts(item, baseUrl));
    }

    // The sound or the video of the entry; a feed can put a picture before it.
    private static Uri? Sound(IEnumerable<SyndicationLink> links, Uri? baseUrl)
    {
        var enclosures = links.Where(l => l.RelationshipType == "enclosure").ToList();
        return Link(
            enclosures.FirstOrDefault(l => l.MediaType is { } type
                && (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
            ?? enclosures.FirstOrDefault(),
            baseUrl);
    }

    private static List<ParsedTranscript>? Transcripts(SyndicationItem item, Uri? baseUrl)
    {
        List<ParsedTranscript>? found = null;
        var seen = 0;
        foreach (var extension in item.ElementExtensions)
        {
            if (extension.OuterName != "transcript" || extension.OuterNamespace != _podcastNamespace)
            {
                continue;
            }

            // Counted with or without an address: each reader starts at the entry's first element again, so the time of
            // thousands of them would grow with the square of their number.
            if (++seen > _maxTranscripts)
            {
                break;
            }

            using var reader = extension.GetReader();
            reader.MoveToContent();
            if (FeedLinks.Web(reader.GetAttribute("url")?.Trim(), baseUrl) is { } url)
            {
                (found ??= []).Add(new ParsedTranscript(url, reader.GetAttribute("type")?.Split(';')[0].Trim().ToLowerInvariant() ?? ""));
            }
        }

        return found;
    }

    private static string Title(TextSyndicationContent? title, bool atom, int limit) =>
        title is null ? "" : atom && title.Type == "text" ? HtmlText.CleanText(title.Text, limit) : HtmlText.HtmlToText(title.Text, limit);

    private static Uri? Alternate(IEnumerable<SyndicationLink> links, Uri? baseUrl) =>
        Link(links.FirstOrDefault(l => l.RelationshipType is null or "alternate"), baseUrl);

    private static Uri? Link(SyndicationLink? link, Uri? baseUrl)
    {
        if (link is null)
        {
            return null;
        }

        return FeedLinks.Web(Absolute(link)) ?? FeedLinks.Web(link.Uri?.OriginalString, baseUrl);
    }

    // Not link.GetAbsoluteUri(): it throws when the address cannot be resolved against xml:base, which fails the whole feed.
    private static Uri? Absolute(SyndicationLink link) =>
        link.Uri is { IsAbsoluteUri: false } relative && link.BaseUri is { } xmlBase
            ? Uri.TryCreate(xmlBase, relative, out var resolved) ? resolved : null
            : link.Uri;

    private static DateTimeOffset? Known(DateTimeOffset value) => value == DateTimeOffset.MinValue ? null : value;

    private static bool TryParseDate(XmlDateTimeData data, out DateTimeOffset value)
    {
        if (!FeedDates.TryParse(data.DateTimeString, out value))
        {
            value = DateTimeOffset.MinValue; // "unknown"
        }

        return true;
    }

    private static bool TryParseUri(XmlUriData data, out Uri value)
    {
        if (!CanonicalUrl.TryCreate(data.UriString?.Trim() ?? "", data.UriKind, out var uri))
        {
            uri = new Uri("about:invalid");
        }

        value = uri;
        return true;
    }

    /// <summary>The text of an element extension: the text content, or the inner markup when it has child elements.</summary>
    private static string? Extension(SyndicationItem item, string name, string ns)
    {
        foreach (var extension in item.ElementExtensions)
        {
            if (extension.OuterName != name || extension.OuterNamespace != ns)
            {
                continue;
            }

            try
            {
                using var reader = extension.GetReader();
                reader.MoveToContent();
                return reader.ReadElementContentAsString();
            }
            catch (Exception e) when (e is XmlException or InvalidOperationException)
            {
                using var reader = extension.GetReader();
                reader.MoveToContent();
                return reader.ReadInnerXml();
            }
        }

        return null;
    }

    private static MemoryStream AsStream(ReadOnlyMemory<byte> body) =>
        MemoryMarshal.TryGetArray(body, out var segment) && segment.Array is { } array
            ? new MemoryStream(array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(body.ToArray(), writable: false);

    private static readonly UTF8Encoding _strictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>The Content-Type charset when it names a known encoding other than UTF-8; otherwise null.</summary>
    private static Encoding? Charset(string? contentType)
    {
        if (contentType is null || CharsetPattern().Match(contentType) is not { Success: true } match)
        {
            return null;
        }

        var name = match.Groups[1].Value;
        if (name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool RegisterCodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    }

    [GeneratedRegex("""charset\s*=\s*"?([^";\s]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CharsetPattern();
}
