using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Books.Epub;

/// <summary>A ready book, as the file needs it.</summary>
/// <param name="Cover">Null for a book without a photo: the file then has no cover.</param>
public sealed record EpubBook(
    long Id, string Title, string? Opening, DateOnly Date, DateTimeOffset ReadyAt, BookContent Content,
    IReadOnlyList<BookSource> Sources, EpubCover? Cover);

/// <param name="Credit">The line its licence asks for, if any.</param>
public sealed record EpubCover(ReadOnlyMemory<byte> Jpeg, string? Credit);

/// <summary>
/// Writes a book as an EPUB. Every page is an element tree, so a text can never become markup. The same book gives the
/// same bytes, so that a retry attaches the same file.
/// </summary>
public static class EpubFile
{
    public const int MaxBytes = 5 * 1024 * 1024;

    private static readonly XNamespace _x = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace _ops = "http://www.idpf.org/2007/ops";
    private static readonly XNamespace _opf = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace _dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace _ncx = "http://www.daisy.org/z3986/2005/ncx/";
    private static readonly XNamespace _container = "urn:oasis:names:tc:opendocument:xmlns:container";

    /// <exception cref="InvalidOperationException">The file is over <see cref="MaxBytes"/>.</exception>
    public static byte[] Build(EpubBook book)
    {
        ArgumentNullException.ThrowIfNull(book);
        var id = Identifier(book.Id);
        var chapters = book.Content.Chapters;

        // In reading order: file, name in the contents, page.
        List<(string File, string Name, XDocument Page)> pages = [("start.xhtml", book.Title, Start(book))];
        pages.AddRange(chapters.Select((c, i) => ($"c{Number(i + 1)}.xhtml", c.Title, Chapter(c, i + 1, book.Sources))));
        pages.Add(("end.xhtml", "About this book", End(book)));

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            // First and stored: this is how a reader recognises the file.
            Add(zip, book, "mimetype", "application/epub+zip"u8.ToArray());
            Add(zip, book, "META-INF/container.xml", Bytes(new XDocument(
                new XElement(_container + "container", new XAttribute("version", "1.0"),
                    new XElement(_container + "rootfiles", new XElement(_container + "rootfile",
                        new XAttribute("full-path", "OEBPS/book.opf"), new XAttribute("media-type", "application/oebps-package+xml")))))));
            Add(zip, book, "OEBPS/book.opf", Bytes(Package(book, id, pages)));
            Add(zip, book, "OEBPS/nav.xhtml", Bytes(Contents(pages)));
            Add(zip, book, "OEBPS/toc.ncx", Bytes(Ncx(book, id, pages)));
            Add(zip, book, "OEBPS/book.css", EpubStyle.Css);
            if (book.Cover is { } cover)
            {
                Add(zip, book, "OEBPS/cover.xhtml", Bytes(Page("Cover", "cover", new XElement(_x + "div", new XAttribute("class", "cover"),
                    new XElement(_x + "img", new XAttribute("src", "cover.jpg"), new XAttribute("alt", "Cover"))))));
                Add(zip, book, "OEBPS/cover.jpg", cover.Jpeg.ToArray());
            }

            foreach (var (file, _, page) in pages)
            {
                Add(zip, book, "OEBPS/" + file, Bytes(page));
            }
        }

        return stream.Length <= MaxBytes
            ? stream.ToArray()
            : throw new InvalidOperationException($"The file of book {Number(book.Id)} is over {Number(MaxBytes)} bytes.");
    }

    private static XDocument Start(EpubBook book)
    {
        var saves = book.Sources.Count(s => s.Kind == BookPieceKind.Save);
        var filled = book.Sources.Count(s => s.Filled);
        var chapters = book.Content.Chapters.Count;
        return Page(book.Title, "frontmatter",
            new XElement(_x + "div", new XAttribute("class", "title"),
                P("k", $"Your book · {book.Date.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)}"),
                new XElement(_x + "h1", Auto(), Text(book.Title)),
                P("m", $"{BookWords.Count(chapters, "chapter", "chapters")} · about {Number(book.Content.Minutes)} min · {BookWords.From(saves, book.Sources.Count - saves - filled, filled)}")),
            book.Opening is { Length: > 0 } opening ? new XElement(_x + "p", new XAttribute("class", "lead"), Auto(), Text(opening)) : null);
    }

    private static XDocument Chapter(BookChapter chapter, int number, IReadOnlyList<BookSource> all)
    {
        var sources = all.ToDictionary(s => (int)s.Number);
        var used = chapter.Blocks.SelectMany(b => b.Sources ?? (b.Source is { } one ? [one] : [])).Concat(chapter.Full.Select(f => f.Source))
            .Distinct().Order().Select(n => sources[n]).ToList();
        var body = new List<object?>
        {
            P("k", $"Chapter {Number(number)} · {Number(chapter.Minutes)} min"),
            new XElement(_x + "h1", Auto(), Text(chapter.Title)),
            chapter.Checked == false ? P("m", "This chapter’s facts couldn’t be checked against its sources this time.") : null,
        };
        foreach (var block in chapter.Blocks)
        {
            if (block.Quote is { } quote)
            {
                body.Add(new XElement(_x + "blockquote", new XElement(_x + "p", Auto(), Text($"“{quote}”"))));
                body.Add(From(sources[block.Source!.Value], block));
            }
            else
            {
                body.Add(new XElement(_x + "p", Auto(), Text(block.Text!), " ", Marks(block.Sources!)));
            }
        }

        if (chapter.Full.Count > 0)
        {
            body.Add(new XElement(_x + "div", new XAttribute("class", "box"),
                new XElement(_x + "h2", "Worth reading in full"),
                chapter.Full.Select(f => new XElement(_x + "p",
                    new XElement(_x + "strong", Auto(), Text(sources[f.Source].Title)), new XElement(_x + "br"),
                    new XElement(_x + "span", Auto(), Text(f.Why))))));
        }

        body.Add(new XElement(_x + "ol", new XAttribute("class", "src"), used.Select(Source)));
        return Page(chapter.Title, "bodymatter", [.. body]);
    }

    private static XElement From(BookSource source, BookBlock quote)
    {
        var at = quote.Seconds is { } seconds ? $" at {QuoteTime.Clock(seconds)}" : "";
        var from = quote.Transcript == true ? $"From the episode’s transcript{at} · “"
            : at.Length > 0 ? $"From the captions{at} · “"
            : "From “";
        return new(_x + "p", new XAttribute("class", "from"), from, Isolated(source.Title), "”", Site(source));
    }

    private static object[] Site(BookSource source) => source.Site.Length > 0 ? [" · ", Isolated(source.Site)] : [];

    private static XElement Marks(IReadOnlyList<int> numbers) =>
        new(_x + "sup", numbers.SelectMany((n, i) => new object[]
        {
            i == 0 ? "" : " ",
            new XElement(_x + "a", new XAttribute("href", $"#s{Number(n)}"), Number(n)),
        }));

    private static XElement Source(BookSource source) =>
        new(_x + "li", new XAttribute("id", $"s{Number(source.Number)}"), new XAttribute("value", Number(source.Number)),
            WebAddress.TryParse(source.Url, out var url)
                ? new XElement(_x + "a", new XAttribute("href", url.AbsoluteUri), Auto(), Text(source.Title))
                : Isolated(source.Title),
            Site(source),
            source.Filled ? " · picked by Tokama" : source.Kind == BookPieceKind.Save ? " · saved by you" : " · a pick you marked Worth it");

    private static XDocument End(EpubBook book)
    {
        var filled = book.Sources.Count(s => s.Filled);
        var from = filled > 0
            ? "the pages you saved, the picks you marked Worth it and the picks Tokama added"
            : "the pages you saved and the picks you marked Worth it";
        // Only a book written with the fact check speaks of it.
        var reading = book.Content.Chapters.Any(c => c.Checked is not null)
            ? ". The AI then read each chapter against its sources once more and corrected what it found; a chapter where that wasn’t "
                + "possible says so under its title. This second reading can miss things too, so follow the links for anything that "
                + "matters to you."
            : ", so follow the links for anything that matters to you.";
        return Page("About this book", "backmatter",
            new XElement(_x + "h1", "About this book"),
            new XElement(_x + "p",
                $"An AI wrote this book from the texts of {from}. Every quote that stands on its own was checked word for "
                + "word, and every number written in digits was found in its source. Everything else is the AI’s own reading of the texts"
                + reading),
            filled > 0 ? new XElement(_x + "p", BookWords.Filled(filled)) : null,
            book.Content.LeftOut is { } left ? new XElement(_x + "p", BookWords.LeftOut(left)) : null,
            book.Cover?.Credit is { } credit ? P("m", $"Cover photo: {credit}") : null);
    }

    private static XDocument Contents(List<(string File, string Name, XDocument Page)> pages) =>
        Page("Contents", "frontmatter", new XElement(_x + "nav", new XAttribute(_ops + "type", "toc"), new XAttribute("id", "toc"),
            new XElement(_x + "h1", "Contents"),
            new XElement(_x + "ol", pages.Select(p =>
                new XElement(_x + "li", new XElement(_x + "a", new XAttribute("href", p.File), Auto(), Text(p.Name)))))));

    private static XDocument Page(string title, string type, params object?[] body) =>
        new(new XDocumentType("html", null, null, null), new XElement(_x + "html",
            new XAttribute(XNamespace.Xmlns + "epub", _ops), new XAttribute("lang", "en"), new XAttribute(XNamespace.Xml + "lang", "en"),
            new XElement(_x + "head",
                new XElement(_x + "title", Text(title)),
                new XElement(_x + "link", new XAttribute("rel", "stylesheet"), new XAttribute("type", "text/css"), new XAttribute("href", "book.css"))),
            new XElement(_x + "body", new XAttribute(_ops + "type", type), body)));

    private static XDocument Package(EpubBook book, string id, List<(string File, string Name, XDocument Page)> pages)
    {
        static XElement Item(string id, string file, string type, string? properties = null) =>
            new(_opf + "item", new XAttribute("id", id), new XAttribute("href", file), new XAttribute("media-type", type),
                properties is null ? null : new XAttribute("properties", properties));
        static XElement Ref(string id) => new(_opf + "itemref", new XAttribute("idref", id));

        const string xhtml = "application/xhtml+xml";
        var ids = pages.Select((p, i) => (Id: $"i{Number(i)}", p.File)).ToList();
        var cover = book.Cover is not null;
        return new XDocument(new XElement(_opf + "package",
            new XAttribute("version", "3.0"), new XAttribute("unique-identifier", "id"), new XAttribute(XNamespace.Xml + "lang", "en"),
            new XElement(_opf + "metadata", new XAttribute(XNamespace.Xmlns + "dc", _dc),
                new XElement(_dc + "identifier", new XAttribute("id", "id"), id),
                new XElement(_dc + "title", Text(book.Title)),
                new XElement(_dc + "language", "en"),
                new XElement(_dc + "creator", "Tokama"),
                new XElement(_dc + "date", book.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                new XElement(_opf + "meta", new XAttribute("property", "dcterms:modified"),
                    book.ReadyAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                cover ? new XElement(_opf + "meta", new XAttribute("name", "cover"), new XAttribute("content", "cover-image")) : null),
            new XElement(_opf + "manifest",
                Item("ncx", "toc.ncx", "application/x-dtbncx+xml"),
                Item("css", "book.css", "text/css"),
                Item("nav", "nav.xhtml", xhtml, "nav"),
                cover ? Item("cover-image", "cover.jpg", "image/jpeg", "cover-image") : null,
                cover ? Item("cover", "cover.xhtml", xhtml) : null,
                ids.Select(p => Item(p.Id, p.File, xhtml))),
            new XElement(_opf + "spine", new XAttribute("toc", "ncx"),
                cover ? Ref("cover") : null, Ref(ids[0].Id), Ref("nav"), ids.Skip(1).Select(p => Ref(p.Id)))));
    }

    private static XDocument Ncx(EpubBook book, string id, List<(string File, string Name, XDocument Page)> pages) =>
        new(new XElement(_ncx + "ncx", new XAttribute("version", "2005-1"),
            new XElement(_ncx + "head", new XElement(_ncx + "meta", new XAttribute("name", "dtb:uid"), new XAttribute("content", id))),
            new XElement(_ncx + "docTitle", new XElement(_ncx + "text", Text(book.Title))),
            new XElement(_ncx + "navMap", pages.Select((p, i) => new XElement(_ncx + "navPoint",
                new XAttribute("id", $"n{Number(i + 1)}"), new XAttribute("playOrder", Number(i + 1)),
                new XElement(_ncx + "navLabel", new XElement(_ncx + "text", Text(p.Name))),
                new XElement(_ncx + "content", new XAttribute("src", p.File)))))));

    private static XAttribute Auto() => new("dir", "auto");

    private static XElement Isolated(string text) => new(_x + "bdi", Text(text));

    private static XElement P(string name, string text) => new(_x + "p", new XAttribute("class", name), Text(text));

    /// <summary>Cleaned as feed text is, and without the characters that XML 1.0 does not allow, escaped or not.</summary>
    private static string Text(string text)
    {
        var clean = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (XmlConvert.IsXmlChar(text[i]))
            {
                clean.Append(text[i]);
            }
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
            {
                clean.Append(text[i]).Append(text[++i]);
            }
        }

        return HtmlText.CleanText(clean.ToString(), int.MaxValue);
    }

    /// <summary>From the book's id alone, so that it never changes and says nothing about the reader.</summary>
    private static string Identifier(long id) =>
        "urn:uuid:" + new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"tokama-book-{Number(id)}")).AsSpan(0, 16)).ToString("D");

    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static byte[] Bytes(XDocument document)
    {
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), NewLineHandling = NewLineHandling.Entitize }))
        {
            document.Save(writer);
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Stored, not compressed: a retried mail needs the same bytes, and the runtime's compression can differ between
    /// hosts. The longest book the writer can make stays well under <see cref="MaxBytes"/> this way.
    /// </summary>
    private static void Add(ZipArchive zip, EpubBook book, string name, byte[] content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = book.ReadyAt.ToUniversalTime();
        using var stream = entry.Open();
        stream.Write(content);
    }
}
