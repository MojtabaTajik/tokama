using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Tokama.Features.Books;
using Tokama.Features.Books.Epub;
using Tokama.Shared.Data.Entities;

namespace Tokama.Tests.Features.Books;

public sealed class EpubFileTests
{
    private const string _hostile = "<script>alert(1)</script> & \"quoted\" ]]> \u0001\uFFFE<b>bold</b> 😀";

    private static readonly DateTimeOffset _readyAt = new(2026, 12, 27, 6, 4, 11, TimeSpan.Zero);

    private static readonly BookSource[] _sources =
    [
        new() { Number = 1, Kind = BookPieceKind.Save, Title = "A winter of bills", Url = "https://warm.example/a?b=1&c=2", Site = "warm.example" },
        new() { Number = 2, Kind = BookPieceKind.Save, Title = "Heat pump at minus 9", Url = "https://video.example/watch", Site = "video.example" },
        new() { Number = 3, Kind = BookPieceKind.Pick, Title = "Grants in January", Url = null, Site = "Home Energy Desk" },
        new() { Number = 4, Kind = BookPieceKind.Pick, Title = "Cold starters", Url = "javascript:alert(1)", Site = "The Slow Loaf" },
    ];

    [Fact]
    public void The_shared_example_reads_and_writes_back_unchanged()
    {
        var json = Example();

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(BookContent.Parse(json).ToJson())));
    }

    [Fact]
    public void The_file_starts_with_a_stored_mimetype_and_the_same_book_gives_the_same_bytes()
    {
        var file = EpubFile.Build(Book());

        Assert.Equal(file, EpubFile.Build(Book()));
        using (var zip = new ZipArchive(new MemoryStream(file)))
        {
            // Nothing is compressed: compression can differ between hosts.
            Assert.All(zip.Entries, e => Assert.Equal(e.Length, e.CompressedLength));
            // A ZIP keeps even seconds, so two builds in a row are equal also without the entry time: check it itself.
            Assert.All(zip.Entries, e => Assert.Equal(new DateTime(2026, 12, 27, 6, 4, 10), e.LastWriteTime.DateTime));
        }

        Assert.Equal(0, BitConverter.ToUInt16(file, 8)); // stored
        Assert.Equal(0, BitConverter.ToUInt16(file, 28)); // no extra field
        Assert.Equal("mimetypeapplication/epub+zip", Encoding.ASCII.GetString(file, 30, 28));
        Assert.Equal(
            ["mimetype", "META-INF/container.xml", "OEBPS/book.opf", "OEBPS/nav.xhtml", "OEBPS/toc.ncx", "OEBPS/book.css",
                "OEBPS/cover.xhtml", "OEBPS/cover.jpg", "OEBPS/start.xhtml", "OEBPS/c1.xhtml", "OEBPS/c2.xhtml", "OEBPS/end.xhtml"],
            Pages(file).Keys);
    }

    [Fact]
    public void Texts_are_never_markup_and_every_file_is_well_formed()
    {
        var content = new BookContent([new BookChapter(_hostile, 9,
            [new BookBlock(Text: _hostile, Sources: [1]), new BookBlock(Quote: _hostile, Source: 1)], [new BookFurther(1, _hostile)])]);
        var source = new BookSource { Number = 1, Kind = BookPieceKind.Save, Title = _hostile, Url = "https://a.example/", Site = _hostile };

        var pages = Pages(EpubFile.Build(Book() with { Title = _hostile, Opening = _hostile, Content = content, Sources = [source] }));

        foreach (var (name, text) in pages.Where(p => p.Key.EndsWith("ml", StringComparison.Ordinal) || p.Key.EndsWith("opf", StringComparison.Ordinal) || p.Key.EndsWith("ncx", StringComparison.Ordinal)))
        {
            var document = Read(text);
            Assert.DoesNotContain(document.Descendants(), e => e.Name.LocalName is "script" or "b");
            Assert.False(text.Contains('\u0001') || text.Contains('\uFFFE'), name);
        }

        Assert.Contains("<script>alert(1)</script> & \"quoted\" ]]>", Read(pages["OEBPS/c1.xhtml"]).Descendants().First(e => e.Name.LocalName == "h1").Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_text_from_outside_has_its_own_direction()
    {
        const string outside = "عنوان (HTML)!";
        var content = new BookContent([new BookChapter(outside, 9,
            [new BookBlock(Text: outside, Sources: [1, 2]), new BookBlock(Quote: outside, Source: 1), new BookBlock(Quote: outside, Source: 2, Seconds: 5)],
            [new BookFurther(1, outside)])]);
        BookSource[] sources =
        [
            new() { Number = 1, Kind = BookPieceKind.Save, Title = outside, Url = "https://a.example/", Site = outside },
            new() { Number = 2, Kind = BookPieceKind.Pick, Title = outside, Url = null, Site = outside },
        ];

        var pages = Pages(EpubFile.Build(Book() with { Title = outside, Opening = outside, Content = content, Sources = sources }));

        var texts = pages.Where(p => p.Key.EndsWith(".xhtml", StringComparison.Ordinal))
            .SelectMany(p => Read(p.Value).Descendants().Where(e => e.Name.LocalName == "body").DescendantNodes().OfType<XText>())
            .Where(t => t.Value.Contains(outside, StringComparison.Ordinal)).ToList();
        Assert.True(texts.Count > 12);
        Assert.All(texts, t => Assert.True(
            t.Parent!.Name.LocalName == "bdi" || t.Parent.Attribute("dir")?.Value == "auto", $"<{t.Parent.Name.LocalName}>{t.Value}"));
    }

    [Fact]
    public void The_longest_book_the_writer_can_make_is_well_under_the_limit()
    {
        // Six chapters, each the 16,000 tokens of an answer as paragraphs of the longest kind, in three bytes a character.
        var chapter = new BookChapter(new string('語', 120), 6_600,
            [.. Enumerable.Range(0, 32).Select(_ => new BookBlock(Text: new string('語', 2_000), Sources: [1, 2, 3, 4]))], []);
        var largest = BookFiles.Covers.Select(c => BookFiles.Cover(c.Name)!)
            .Select(c => c with { Jpeg = CoverDrawing.Draw(c.Jpeg.Span, "A book", new DateOnly(2027, 1, 3)) })
            .MaxBy(c => c.Jpeg.Length);

        var file = EpubFile.Build(Book() with { Content = new BookContent([.. Enumerable.Repeat(chapter, 6)]), Cover = largest });

        Assert.InRange(file.Length, 1, EpubFile.MaxBytes / 2);
    }

    [Theory]
    [InlineData(0, "from 2 saves and 2 picks you marked Worth it", null)]
    [InlineData(1, "from 2 saves and 1 pick you marked Worth it, and 1 picked by Tokama",
        "This week had fewer pieces of your own than your book needs, so Tokama added the best pick from your digests. It is marked “picked by Tokama” in the sources.")]
    [InlineData(2, "from 2 saves, and 2 picked by Tokama",
        "This week had fewer pieces of your own than your book needs, so Tokama added 2 of the best picks from your digests. They are marked “picked by Tokama” in the sources.")]
    public void The_file_marks_what_Tokama_added_and_says_nothing_of_it_in_another_book(int filled, string from, string? sentence)
    {
        BookSource[] sources =
        [
            .. _sources.Select(s => new BookSource { Number = s.Number, Kind = s.Kind, Title = s.Title, Url = s.Url, Site = s.Site, Filled = s.Number > 4 - filled }),
        ];

        var pages = Pages(EpubFile.Build(Book() with { Sources = sources }));

        Assert.EndsWith(" min · " + from, Read(pages["OEBPS/start.xhtml"]).Descendants().First(e => e.Attribute("class")?.Value == "m").Value, StringComparison.Ordinal);
        Assert.Equal(sentence, Read(pages["OEBPS/end.xhtml"]).Descendants().Where(e => e.Name.LocalName == "p").Skip(1).SingleOrDefault()?.Value);
        Assert.StartsWith(
            "An AI wrote this book from the texts of " + (filled > 0
                ? "the pages you saved, the picks you marked Worth it and the picks Tokama added."
                : "the pages you saved and the picks you marked Worth it.") + " Every quote",
            Read(pages["OEBPS/end.xhtml"]).Descendants().First(e => e.Name.LocalName == "p").Value, StringComparison.Ordinal);
        var items = pages.Where(p => p.Key.StartsWith("OEBPS/c", StringComparison.Ordinal) && p.Key.EndsWith("xhtml", StringComparison.Ordinal))
            .SelectMany(p => Read(p.Value).Descendants().Where(e => e.Name.LocalName == "li")).ToList();
        Assert.All(items, li => Assert.EndsWith(
            sources.Single(s => $"s{s.Number}" == li.Attribute("id")!.Value) is { Filled: true } ? " · picked by Tokama"
                : li.Attribute("id")!.Value is "s1" or "s2" ? " · saved by you" : " · a pick you marked Worth it",
            li.Value, StringComparison.Ordinal));
        Assert.Equal(filled > 0, string.Concat(pages.Values).Contains("picked by Tokama", StringComparison.Ordinal));
    }

    [Fact]
    public void A_retired_photo_stays_with_its_book_and_every_shipped_photo_is_in_the_list()
    {
        var name = BookFiles.Covers[0].Name;

        Assert.NotNull(BookFiles.Cover([new CoverPhoto(name, Offered: false)], name));
        Assert.Null(BookFiles.Cover([], name));
        const string prefix = "Tokama.Features.Books.Covers.";
        Assert.Equal(
            typeof(BookFiles).Assembly.GetManifestResourceNames()
                .Where(r => r.StartsWith(prefix, StringComparison.Ordinal) && r.EndsWith(".jpg", StringComparison.Ordinal))
                .Select(r => r[prefix.Length..]).Order(StringComparer.Ordinal),
            BookFiles.Covers.Select(c => c.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_chapter_links_only_web_addresses_and_says_where_a_quote_is_from()
    {
        var pages = Pages(EpubFile.Build(Book()));
        var links = Read(pages["OEBPS/c1.xhtml"]).Descendants().Where(e => e.Name.LocalName == "a").Select(e => e.Attribute("href")!.Value).ToList();

        Assert.Equal(["#s1", "#s2", "#s1", "https://warm.example/a?b=1&c=2", "https://video.example/watch"], links);
        Assert.Contains(
            "From the captions at 12:34 · “Heat pump at minus 9” · video.example",
            Read(pages["OEBPS/c1.xhtml"]).Descendants().Where(e => e.Name.LocalName == "p").Select(e => e.Value));
        Assert.Contains(
            "Cold starters · The Slow Loaf · a pick you marked Worth it",
            Read(pages["OEBPS/c2.xhtml"]).Descendants().Where(e => e.Name.LocalName == "li").Select(e => e.Value));
        Assert.DoesNotContain("javascript", pages["OEBPS/c2.xhtml"], StringComparison.Ordinal);
        Assert.Contains("Your book · Sunday 27 December 2026", pages["OEBPS/start.xhtml"], StringComparison.Ordinal);
        Assert.Contains("2 chapters · about 2 min · from 2 saves and 2 picks you marked Worth it", pages["OEBPS/start.xhtml"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(754, "From the episode’s transcript at 12:34 · “Easy miles” · show.example")]
    [InlineData(3723, "From the episode’s transcript at 1:02:03 · “Easy miles” · show.example")]
    [InlineData(null, "From the episode’s transcript · “Easy miles” · show.example")]
    public void A_quote_from_an_episode_says_that_it_is_from_its_transcript(int? seconds, string label)
    {
        var content = new BookContent([new BookChapter("Running", 20,
            [new BookBlock(Text: "Good.", Sources: [1]), new BookBlock(Quote: "an easy run", Source: 1, Seconds: seconds, Transcript: true)], [])]);
        var source = new BookSource { Number = 1, Kind = BookPieceKind.Save, Title = "Easy miles", Url = "https://show.example/a", Site = "show.example" };

        var pages = Pages(EpubFile.Build(Book() with { Content = BookContent.Parse(content.ToJson()), Sources = [source] }));

        Assert.Contains(label, Read(pages["OEBPS/c1.xhtml"]).Descendants().Where(e => e.Name.LocalName == "p").Select(e => e.Value));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(1, "1 piece didn’t pass Tokama’s checks, so this book was written without it.")]
    [InlineData(3, "3 pieces didn’t pass Tokama’s checks, so this book was written without them.")]
    public void The_last_page_says_how_many_pieces_were_left_out(int? pieces, string? sentence)
    {
        var content = BookContent.Parse(Example()) with { LeftOut = pieces };
        Assert.Equal(pieces, BookContent.Parse(content.ToJson()).LeftOut);

        var end = Read(Pages(EpubFile.Build(Book() with { Content = content }))["OEBPS/end.xhtml"]);

        Assert.Equal(sentence, end.Descendants().Where(e => e.Name.LocalName == "p").Skip(1).SingleOrDefault()?.Value);
    }

    [Theory]
    [InlineData(null, null)] // written before the check
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void The_file_says_which_chapter_could_not_be_checked(bool? first, bool? second)
    {
        const string note = "This chapter’s facts couldn’t be checked against its sources this time.";
        const string start = "An AI wrote this book from the texts of the pages you saved and the picks you marked Worth it. Every quote "
            + "that stands on its own was checked word for word, and every number written in digits was found in its source. "
            + "Everything else is the AI’s own reading of the texts";
        var content = BookContent.Parse(Example());
        content = content with { Chapters = [content.Chapters[0] with { Checked = first }, content.Chapters[1] with { Checked = second }] };

        var pages = Pages(EpubFile.Build(Book() with { Content = BookContent.Parse(content.ToJson()) }));

        foreach (var (file, state) in new[] { ("OEBPS/c1.xhtml", first), ("OEBPS/c2.xhtml", second) })
        {
            var body = Read(pages[file]).Descendants().Single(e => e.Name.LocalName == "body").Elements().ToList();
            Assert.Equal("h1", body[1].Name.LocalName);
            Assert.Equal(state == false ? 1 : 0, body.Count(e => e.Value == note));
            Assert.Equal(state == false, body[2].Value == note);
        }

        Assert.Equal(
            start + (first is null && second is null
                ? ", so follow the links for anything that matters to you."
                : ". The AI then read each chapter against its sources once more and corrected what it found; a chapter where that "
                    + "wasn’t possible says so under its title. This second reading can miss things too, so follow the links for "
                    + "anything that matters to you."),
            Read(pages["OEBPS/end.xhtml"]).Descendants().First(e => e.Name.LocalName == "p").Value);
    }

    [Fact]
    public void A_book_without_a_photo_has_no_cover()
    {
        var pages = Pages(EpubFile.Build(Book() with { Cover = null }));

        Assert.DoesNotContain(pages.Keys, k => k.Contains("cover", StringComparison.Ordinal));
        Assert.DoesNotContain("cover", pages["OEBPS/book.opf"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a b c", "a", "a", 0, "b")]
    [InlineData("a b c", "a b", "b", 0, "c")]
    [InlineData("a b c", "a b c", "b", 1, "c")] // all used: any but the newest
    [InlineData("a", "a", "a", 0, "a")]
    [InlineData("b c", "a", "a", 0, "b")] // the newest book's photo is retired
    [InlineData("", "a", "a", 0, null)]
    public void A_new_book_gets_a_photo_the_reader_has_not_had(string offered, string used, string newest, int draw, string? expected) =>
        Assert.Equal(expected, CoverPick.Choose(
            offered.Split(' ', StringSplitOptions.RemoveEmptyEntries), used.Split(' '), newest, count => Math.Min(draw, count - 1)));

    [Fact]
    public void Every_photo_is_a_clean_jpeg_of_the_right_size_with_a_licence()
    {
        var licences = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Features", "Books", "Fixtures", "LICENSES.md"));
        Assert.NotEmpty(BookFiles.Covers);
        Assert.Equal(BookFiles.Covers.Count, BookFiles.Covers.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count());
        foreach (var photo in BookFiles.Covers)
        {
            var jpeg = BookFiles.Cover(photo.Name)!.Jpeg.Span;
            Assert.InRange(jpeg.Length, 4, 300_000);
            Assert.Equal((0xFF, 0xD8), (jpeg[0], jpeg[1]));

            // The photo's own section names its licence, and the hash of the file as it shipped: it is never changed.
            var entry = Assert.Single(licences.Split("\n## "), s => s.StartsWith(photo.Name + "\n", StringComparison.Ordinal));
            Assert.Contains("\n- Licence: ", entry, StringComparison.Ordinal);
            Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(jpeg)), entry, StringComparison.Ordinal);
            var size = (0, 0);
            for (var i = 2; jpeg[i + 1] != 0xDA; i += 2 + ((jpeg[i + 2] << 8) | jpeg[i + 3]))
            {
                // APP1 to APP15 and comments: where a camera, a position or a name would be.
                Assert.False(jpeg[i + 1] is (>= 0xE1 and <= 0xEF) or 0xFE, $"{photo.Name} has metadata.");
                if (jpeg[i + 1] is 0xC0 or 0xC2)
                {
                    size = ((jpeg[i + 7] << 8) | jpeg[i + 8], (jpeg[i + 5] << 8) | jpeg[i + 6]);
                }
            }

            Assert.Equal((1000, 1600), size);
        }
    }

    internal static string Example() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Features", "Books", "Fixtures", "book-content.json"));

    private static EpubBook Book() => new(
        42, "Heat, and a loaf", "Two chapters this week.", new DateOnly(2026, 12, 27), _readyAt, BookContent.Parse(Example()), _sources,
        BookFiles.Cover(BookFiles.Covers[0].Name));

    internal static Dictionary<string, string> Pages(byte[] file)
    {
        using var zip = new ZipArchive(new MemoryStream(file));
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    private static XDocument Read(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        return XDocument.Load(reader);
    }
}
