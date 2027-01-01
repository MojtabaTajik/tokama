using System.Text;
using Microsoft.AspNetCore.Builder;
using Tokama.Shared.Feeds;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Shared.Feeds;

public sealed class FeedParserTests
{
    private static readonly Uri _base = new("https://base.example/feeds/a.xml");
    private static readonly Encoding _windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Shared", "Feeds", "Fixtures", name));

    private static ParsedFeed? Parse(string xml, string? contentType = null) =>
        FeedParser.Parse(Encoding.UTF8.GetBytes(xml), contentType, _base);

    private static string Rss(string items, string head = "") =>
        $"""<?xml version="1.0"?>{head}<rss version="2.0"><channel><title>T</title><link>https://t.example/</link>{items}</channel></rss>""";

    [Fact]
    public void Rss_with_cdata_html_content_and_creators()
    {
        var feed = FeedParser.Parse(Fixture("rss-cdata.xml"), "application/rss+xml", _base)!;

        Assert.Equal(FeedFormat.Rss20, feed.Format);
        Assert.Equal("Example & Sons Blog", feed.Title);
        Assert.Equal(new Uri("https://blog.example/"), feed.SiteUrl);
        Assert.Equal(3, feed.Entries.Count);
        var first = feed.Entries[0];
        Assert.Equal("https://blog.example/?p=1", first.Id);
        Assert.Equal(new Uri("https://blog.example/first/"), first.Link);
        Assert.Equal("First post", first.Title);
        Assert.Equal("Ann Author", first.Author);
        Assert.Contains("The full <b>text</b>", first.ContentHtml, StringComparison.Ordinal);
        Assert.Contains("Short <b>summary</b>", first.SummaryHtml, StringComparison.Ordinal);
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture), first.Published);
        Assert.Equal("Bob", feed.Entries[1].Author);
        Assert.Null(feed.Entries[1].ContentHtml);
        Assert.Equal(DateTimeOffset.Parse("2026-12-19T13:00:00Z", System.Globalization.CultureInfo.InvariantCulture), feed.Entries[2].Published);
        Assert.Equal("Plain <i>escaped</i> text", feed.Entries[2].SummaryHtml);
    }

    [Fact]
    public void Atom_with_xhtml_content_xml_base_and_both_dates()
    {
        var feed = FeedParser.Parse(Fixture("atom-xhtml.xml"), "application/atom+xml", _base)!;

        Assert.Equal(FeedFormat.Atom10, feed.Format);
        Assert.Equal("Atom & Example", feed.Title);
        Assert.Equal(new Uri("https://atom.example/blog/"), feed.SiteUrl);
        var first = feed.Entries[0];
        Assert.Equal("List<T> explained", first.Title);
        Assert.Equal(new Uri("https://atom.example/blog/posts/list-t"), first.Link);
        Assert.Equal("Carol", first.Author);
        Assert.Equal("A short summary.", first.SummaryText);
        Assert.Contains("Generic <em>lists</em>", first.ContentHtml, StringComparison.Ordinal);
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture), first.Published);
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture), first.Updated);
        var second = feed.Entries[1];
        Assert.Equal("Escaped html title", second.Title);
        Assert.Null(second.Published);
        Assert.Equal("<p>HTML &amp; more</p>", second.ContentHtml);
    }

    [Fact]
    public void Rss10_rdf_with_about_ids_dc_dates_and_content()
    {
        var feed = FeedParser.Parse(Fixture("rss10-rdf.xml"), null, _base)!;

        Assert.Equal(FeedFormat.Rss10, feed.Format);
        Assert.Equal("RDF Example", feed.Title);
        Assert.Equal(new Uri("https://rdf.example/"), feed.SiteUrl);
        Assert.Equal(2, feed.Entries.Count);
        var a = feed.Entries[0];
        Assert.Equal("https://rdf.example/a", a.Id);
        Assert.Equal(new Uri("https://rdf.example/a"), a.Link);
        Assert.Equal("Item A", a.Title);
        Assert.Equal("Dave", a.Author);
        Assert.Equal("<p>Body of A</p>", a.ContentHtml);
        Assert.Equal("Summary of <b>A</b>", a.SummaryHtml);
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture), a.Published);
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture), feed.Entries[1].Published);
    }

    [Fact]
    public void Json_feed_11_with_authors_numeric_ids_and_a_1_0_author()
    {
        var feed = FeedParser.Parse(Fixture("jsonfeed-11.json"), "application/feed+json", _base)!;

        Assert.Equal(FeedFormat.JsonFeed, feed.Format);
        Assert.Equal("JSON Example", feed.Title);
        Assert.Equal(new Uri("https://json.example/"), feed.SiteUrl);
        Assert.Equal(["1", "2", "3"], feed.Entries.Select(e => e.Id));
        Assert.Equal("Eve", feed.Entries[0].Author);
        Assert.Equal("<p>Hello <b>JSON</b></p>", feed.Entries[0].ContentHtml);
        Assert.Equal("S1", feed.Entries[0].SummaryText);
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T11:00:00Z", System.Globalization.CultureInfo.InvariantCulture), feed.Entries[0].Updated);
        Assert.Equal("Two <T>", feed.Entries[1].Title);
        Assert.Equal("Plain <T> text", feed.Entries[1].ContentText);
        Assert.Null(feed.Entries[1].ContentHtml);
        Assert.Equal("Frank", feed.Entries[2].Author);
    }

    [Fact]
    public void A_feed_with_no_dates_has_null_dates_and_a_future_date_is_returned_as_it_is()
    {
        var none = FeedParser.Parse(Fixture("no-dates.xml"), null, _base)!;
        Assert.All(none.Entries, e => Assert.Null(e.Published ?? e.Updated));

        var future = FeedParser.Parse(Fixture("future-date.xml"), null, _base)!;
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), future.Entries.Single().Published);
    }

    [Fact]
    public void Malformed_xml_gives_null() => Assert.Null(FeedParser.Parse(Fixture("malformed.xml"), null, _base));

    [Fact]
    public void Rss_091_with_its_public_doctype_parses()
    {
        var feed = FeedParser.Parse(Fixture("rss091-netscape.xml"), null, _base)!;
        Assert.Equal("Old item", feed.Entries.Single().Title);
    }

    [Fact]
    public void A_wrong_encoding_label_falls_back_to_utf8()
    {
        var xml = """<?xml version="1.0" encoding="bogus-8"?><rss version="2.0"><channel><title>café</title></channel></rss>""";
        Assert.Equal("café", Parse(xml)!.Title);
    }

    [Fact]
    public void The_charset_of_the_content_type_decodes_bytes_the_document_labels_wrongly()
    {
        var latin = _windows1252;
        var wrongLabel = latin.GetBytes("""<?xml version="1.0" encoding="utf-8"?><rss version="2.0"><channel><title>café</title></channel></rss>""");
        Assert.Equal("café", FeedParser.Parse(wrongLabel, "application/rss+xml; charset=windows-1252", _base)!.Title);

        var rightLabel = latin.GetBytes("""<?xml version="1.0" encoding="windows-1252"?><rss version="2.0"><channel><title>café</title></channel></rss>""");
        Assert.Equal("café", FeedParser.Parse(rightLabel, null, _base)!.Title);
    }

    [Fact]
    public void Html_entities_that_xml_lacks_are_rewritten_once()
    {
        var feed = Parse(Rss("<item><title>caf&eacute;&nbsp;bar &amp; &amp;lt;b&amp;gt;</title></item>"))!;
        Assert.Equal("café bar & <b>", feed.Entries.Single().Title);

        // Declared ISO-8859-1 with a raw 0xE9 byte, and an entity.
        var latin = Encoding.Latin1.GetBytes("""<?xml version="1.0" encoding="ISO-8859-1"?><rss version="2.0"><channel><title>caf&eacute; é</title></channel></rss>""");
        Assert.Equal("café é", FeedParser.Parse(latin, null, _base)!.Title);

        Assert.Null(Parse(Rss("<item><title>&bogus;</title></item>")));
    }

    [Fact]
    public async Task External_entities_are_never_resolved()
    {
        await using var canary = await LocalHttpServer.StartAsync(app => app.MapGet("/{**path}", () => "root:x:0:0"));
        var port = canary.Port;

        var file = Rss("<item><title>&xxe;</title></item>", """<!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>""");
        var http = Rss("<item><title>&xxe;</title></item>", $"""<!DOCTYPE rss [<!ENTITY xxe SYSTEM "http://127.0.0.1:{port}/canary">]>""");
        var dtd = Rss("<item><title>ok</title></item>", $"""<!DOCTYPE rss SYSTEM "http://127.0.0.1:{port}/x.dtd">""");
        var parameter = Rss("<item><title>ok</title></item>", $"""<!DOCTYPE rss [<!ENTITY % p SYSTEM "http://127.0.0.1:{port}/p"> %p;]>""");
        // A DOCTYPE that declares nbsp as a file must give U+00A0 through the rewrite, never the file.
        var declared = Rss("<item><title>a&nbsp;b</title></item>", """<!DOCTYPE rss [<!ENTITY nbsp SYSTEM "file:///etc/passwd">]>""");

        Assert.Null(Parse(file));
        Assert.Null(Parse(http));
        Assert.Equal("ok", Parse(dtd)!.Entries.Single().Title);
        _ = Parse(parameter); // parses or gives null; it must not fetch
        var title = Parse(declared)!.Entries.Single().Title;
        Assert.Equal("a b", title);
        Assert.DoesNotContain("root:", title, StringComparison.Ordinal);
        Assert.Equal(0, canary.Requests);
    }

    // A reader of an element starts at the entry's first one, so reading all of them would take many seconds.
    [Fact]
    public void Only_ten_transcript_elements_of_an_entry_are_looked_at()
    {
        var empty = string.Concat(Enumerable.Repeat("<p:transcript/>", 32_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var feed = Parse(Rss(
            $"""<item xmlns:p="https://podcastindex.org/namespace/1.0"><title>x</title>{empty}<p:transcript url="https://a.example/t.vtt"/></item>"""));

        Assert.Null(Assert.Single(feed!.Entries).Transcripts);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
    }

    [Theory]
    [InlineData("audio/mpeg")]
    [InlineData("video/mp4")]
    public void The_sound_is_the_enclosure_that_plays_and_a_transcripts_type_has_no_parameters(string type)
    {
        var feed = Parse(Rss(
            $"""<item xmlns:p="https://podcastindex.org/namespace/1.0"><title>x</title><enclosure url="https://a.example/cover.jpg" type="image/jpeg" length="1"/><enclosure url="https://a.example/show" type="{type}" length="1"/><p:transcript url="https://a.example/t.vtt" type="Text/VTT; charset=utf-8"/></item>"""));

        var entry = Assert.Single(feed!.Entries);
        Assert.Equal("https://a.example/show", entry.Sound!.AbsoluteUri);
        Assert.Equal("text/vtt", Assert.Single(entry.Transcripts!).Type);
    }

    [Fact]
    public void Nested_entities_do_not_expand()
    {
        var sb = new StringBuilder("<!DOCTYPE rss [<!ENTITY lol0 \"lol\">");
        for (var i = 1; i < 10; i++)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"<!ENTITY lol{i} \"{string.Concat(Enumerable.Repeat($"&lol{i - 1};", 10))}\">");
        }

        sb.Append("]>");
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(Parse(Rss("<item><title>&lol9;</title></item>", sb.ToString())));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    [Fact]
    public void A_document_over_20_million_characters_gives_null() =>
        Assert.Null(Parse(Rss($"<item><title>x</title><description>{new string('a', 20_000_001)}</description></item>")));

    [Fact]
    public void Huge_entry_counts_stop_at_5000_in_document_order()
    {
        var rss = new StringBuilder("""<?xml version="1.0"?><rss version="2.0"><channel><title>T</title>""");
        var atom = new StringBuilder("""<?xml version="1.0"?><feed xmlns="http://www.w3.org/2005/Atom"><title>T</title>""");
        var json = new StringBuilder("""{"version":"https://jsonfeed.org/version/1.1","title":"T","items":[""");
        for (var i = 0; i < 50_000; i++)
        {
            rss.Append(System.Globalization.CultureInfo.InvariantCulture, $"<item><title>t{i}</title><guid>g{i}</guid></item>");
            atom.Append(System.Globalization.CultureInfo.InvariantCulture, $"<entry><title>t{i}</title><id>g{i}</id></entry>");
            if (i < 10_000)
            {
                json.Append(System.Globalization.CultureInfo.InvariantCulture, $"{(i == 0 ? "" : ",")}{{\"id\":\"g{i}\",\"title\":\"t{i}\"}}");
            }
        }

        rss.Append("</channel></rss>");
        atom.Append("</feed>");
        json.Append("]}");

        foreach (var document in new[] { rss.ToString(), atom.ToString(), json.ToString() })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var feed = Parse(document)!;
            Assert.Equal(5_000, feed.Entries.Count);
            Assert.Equal("g0", feed.Entries[0].Id);
            Assert.Equal("g4999", feed.Entries[^1].Id);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        }
    }

    [Theory]
    [InlineData("<html><body><p>Not a feed</p></body></html>")]
    [InlineData("""{"title":"no version","items":[]}""")]
    [InlineData("""{"version":"https://evil.example/jsonfeed.org/version/1","items":[]}""")]
    [InlineData("""<feed xmlns="http://purl.org/atom/ns#"><title>Atom 0.3</title></feed>""")]
    [InlineData("<feed><title>No namespace</title></feed>")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("just text")]
    public void Not_a_feed_gives_null(string body) => Assert.Null(Parse(body));

    [Fact]
    public void Json_nested_1000_deep_gives_null() =>
        Assert.Null(Parse("""{"version":"https://jsonfeed.org/version/1.1","items":[""" + new string('[', 1000) + new string(']', 1000) + "]}"));

    [Fact]
    public void One_bad_value_does_not_fail_the_feed()
    {
        var feed = Parse(Rss("""
            <item><title>A</title><pubDate>not a date</pubDate><link>https://t.example/a</link></item>
            <item><title>B</title><link>http://[bad</link></item>
            <item><title>C</title><link>javascript:alert(1)</link></item>
            <item><title>D</title><link>https://t.example/d</link></item>
            """))!;

        Assert.Equal(4, feed.Entries.Count);
        Assert.Null(feed.Entries[0].Published);
        Assert.Null(feed.Entries[1].Link);
        Assert.Null(feed.Entries[2].Link);
        Assert.Equal(new Uri("https://t.example/d"), feed.Entries[3].Link);

        var json = Parse("""{"version":"https://jsonfeed.org/version/1.1","items":[{"id":"1","title":"bad \ud800 here","url":"https://t.example/1"},{"id":"2","title":"fine"}]}""")!;
        Assert.Equal(2, json.Entries.Count);
        Assert.Equal("fine", json.Entries[1].Title);
    }

    [Theory]
    [InlineData("https://\u00AD.example/p")] // no ASCII form
    [InlineData("https://\u202E./p")] // comes out as https://./p, which does not parse again
    [InlineData("//a..b/p")] // cannot be resolved against xml:base
    [InlineData("//\u202E/x")] // Uri.TryCreate throws
    [InlineData("\\\\\u202E\\x")] // Uri.TryCreate throws, also against a base address
    public void A_broken_address_costs_only_its_own_link(string bad)
    {
        var rss = $"""
            <rss version="2.0" xml:base="https://e.example/"><channel><title>T</title><link>{bad}</link>
            <item><link>{bad}</link></item><item><link>/ok</link></item></channel></rss>
            """;
        var atom = $"""
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="https://e.example/"><title>T</title><link href="{bad}"/>
            <entry><link href="{bad}"/></entry><entry><link href="/ok"/></entry></feed>
            """;

        foreach (var xml in new[] { rss, atom })
        {
            var feed = Parse(xml);

            Assert.NotNull(feed);
            Assert.Null(feed.SiteUrl);
            Assert.Equal([null, new Uri("https://e.example/ok")], feed.Entries.Select(e => e.Link));
        }
    }

    [Theory]
    [InlineData("/post", "https://base.example/post", "https://xml.example/post")]
    [InlineData("//cdn.example/post", "https://cdn.example/post", "https://cdn.example/post")]
    public void A_link_that_starts_with_a_slash_is_resolved_against_the_base_address(string link, string plain, string underXmlBase)
    {
        const string xmlBase = "xml:base=\"https://xml.example/sub/\"";
        string Rss20(string attribute) => $"""<rss version="2.0" {attribute}><channel><title>T</title><item><link>{link}</link></item></channel></rss>""";
        string Atom(string attribute) => $"""<feed xmlns="http://www.w3.org/2005/Atom" {attribute}><title>T</title><entry><link href="{link}"/></entry></feed>""";
        var rdf = $"""
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns="http://purl.org/rss/1.0/">
            <channel><title>T</title></channel><item><link>{link}</link></item></rdf:RDF>
            """;
        var json = $$"""{"version":"https://jsonfeed.org/version/1.1","items":[{"id":"1","url":"{{link}}"}]}""";

        Assert.All(
            (string[])[Rss20(""), Atom(""), rdf, json],
            feed => Assert.Equal(new Uri(plain), Parse(feed)!.Entries.Single().Link));
        Assert.All(
            (string[])[Rss20(xmlBase), Atom(xmlBase)],
            feed => Assert.Equal(new Uri(underXmlBase), Parse(feed)!.Entries.Single().Link));
    }

    [Theory]
    [InlineData("https://münchen.example/a")]
    [InlineData("https://[2001:db8::1]:8443/a")]
    [InlineData("https://site.example:8443/a")]
    public void A_good_link_with_an_unusual_host_stays(string link) =>
        Assert.Equal(new Uri(link), Parse(Rss($"<item><link>{link}</link></item>"))!.Entries.Single().Link);

    [Fact]
    public void A_600_character_guid_is_kept_by_the_parser()
    {
        var guid = new string('g', 600);
        Assert.Equal(guid, Parse(Rss($"<item><title>A</title><guid>{guid}</guid></item>"))!.Entries.Single().Id);
    }

    [Fact]
    public void A_utf8_bom_is_skipped_for_xml_and_json()
    {
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        Assert.NotNull(FeedParser.Parse(bom.Concat(Fixture("rss-cdata.xml")).ToArray(), null, _base));
        Assert.NotNull(FeedParser.Parse(bom.Concat(Fixture("jsonfeed-11.json")).ToArray(), null, _base));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(250, false)]
    public void Xml_nested_deeper_than_200_elements_is_not_a_feed(int depth, bool parses)
    {
        var nested = string.Concat(Enumerable.Repeat("<a>", depth)) + string.Concat(Enumerable.Repeat("</a>", depth));

        Assert.Equal(parses, Parse(Rss($"<item><title>x</title><x:ext xmlns:x=\"urn:x\">{nested}</x:ext></item>")) is not null);
    }

    private static string Declarations(int count) =>
        string.Concat(Enumerable.Range(0, count).Select(i => $" xmlns:n{i}=\"urn:n{i}\""));

    [Theory]
    [InlineData(20, true)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void At_most_64_namespace_declarations_are_in_scope(int declarations, bool parses)
    {
        // One on the root and the rest further down: what counts is all that apply at one place.
        var xml = $"""<rss version="2.0" xmlns:r="urn:r"><channel><title>T</title><item><title>x</title><x{Declarations(declarations - 1)}>{string.Concat(Enumerable.Repeat("<c/>", 10_000))}</x></item></channel></rss>""";

        Assert.Equal(parses, Parse(xml) is not null);
    }

    [Fact]
    public void Declarations_that_have_ended_do_not_count()
    {
        var items = string.Concat(Enumerable.Repeat($"<item><title>x</title><x{Declarations(40)}/><y{Declarations(40)}></y></item>", 3));

        Assert.Equal(3, Parse(Rss(items))!.Entries.Count);
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(60, false)]
    public void The_namespace_addresses_of_all_elements_and_attributes_are_at_most_5_million_characters(int uses, bool parses)
    {
        // An address of 100,000 characters, used in turn by an element and by an attribute.
        var children = string.Concat(Enumerable.Range(0, uses).Select(i => i % 2 == 0 ? "<p:c/>" : "<c p:a=\"\"/>"));
        var xml = Rss($"<item><title>x</title><x xmlns:p=\"urn:{new string('x', 100_000)}\">{children}</x></item>");
        var before = GC.GetAllocatedBytesForCurrentThread();

        var feed = Parse(xml);

        Assert.Equal(parses, feed is not null);
        // Refused before anything is copied: the document itself is under 1 MB.
        Assert.True(parses || GC.GetAllocatedBytesForCurrentThread() - before < 5_000_000);
    }

    // A base of 100,000 characters, copied for each of 500 items: by an xml:base of their own, or by a relative link.
    [Theory]
    [InlineData("<item xml:base=\"x\"><title>x</title></item>")]
    [InlineData("<item><title>x</title><link>y</link></item>")]
    public void A_long_base_address_is_not_copied_for_every_item(string item)
    {
        var xml = $"""<rss version="2.0" xml:base="http://a.example/{new string('l', 100_000)}/"><channel><title>T</title>{string.Concat(Enumerable.Repeat(item, 500))}</channel></rss>""";
        var before = GC.GetAllocatedBytesForCurrentThread();

        var feed = Parse(xml);

        Assert.Null(feed);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 5_000_000);
    }

    [Fact]
    public void Nested_base_addresses_resolve_the_link_of_an_entry()
    {
        var xml = """<feed xmlns="http://www.w3.org/2005/Atom" xml:base="https://e.example/a/"><title>T</title><entry xml:base="b/"><title>x</title><link href="c"/></entry></feed>""";

        Assert.Equal(new Uri("https://e.example/a/b/c"), Parse(xml)!.Entries[0].Link);
    }

    [Theory]
    [InlineData(1_000, true)]
    [InlineData(1_001, false)]
    public void An_element_has_at_most_1000_attributes(int attributes, bool parses)
    {
        var all = string.Concat(Enumerable.Range(0, attributes).Select(i => $" a{i}=\"\""));

        Assert.Equal(parses, Parse(Rss($"<item><title>x</title><x{all}/></item>")) is not null);
    }

    [Fact]
    public void A_feed_with_the_usual_namespaces_is_read()
    {
        const string root = """
            <rss version="2.0" xmlns:content="http://purl.org/rss/1.0/modules/content/" xmlns:wfw="http://wellformedweb.org/CommentAPI/"
              xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:atom="http://www.w3.org/2005/Atom" xmlns:sy="http://purl.org/rss/1.0/modules/syndication/"
              xmlns:slash="http://purl.org/rss/1.0/modules/slash/" xmlns:media="http://search.yahoo.com/mrss/"
              xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd" xmlns:podcast="https://podcastindex.org/namespace/1.0"
              xmlns:googleplay="http://www.google.com/schemas/play-podcasts/1.0" xmlns:georss="http://www.georss.org/georss">
            """;
        var item = "<item><title>x</title><dc:creator>Ann</dc:creator><content:encoded>&lt;p&gt;text&lt;/p&gt;</content:encoded>" +
            "<media:content url=\"https://m.example/a.jpg\"><media:title>t</media:title></media:content><itunes:duration>10</itunes:duration></item>";
        var xml = root + "<channel><title>T</title><atom:link rel=\"self\" href=\"https://t.example/f\"/>" +
            string.Concat(Enumerable.Repeat(item, 1_000)) + "</channel></rss>";

        var feed = Parse(xml)!;

        Assert.Equal(1_000, feed.Entries.Count);
        Assert.Equal("Ann", feed.Entries[0].Author);
    }

    // Reading nested elements as one string costs time quadratic in the depth, so without the depth limit a 1 MB body holds
    // the single fetch worker for minutes. (Deep nesting does not crash the runtime; the limit exists for the time.)
    [Fact]
    public void Content_nested_100000_deep_returns_quickly()
    {
        const int depth = 100_000;
        var open = string.Concat(Enumerable.Repeat("<a>", depth));
        var close = string.Concat(Enumerable.Repeat("</a>", depth));
        var documents = new[]
        {
            Rss($"<item><title>x</title><description>{open}{close}</description></item>"),
            // Unknown elements are kept by Syndication as extensions, the path that really walks the nesting.
            Rss($"<item><title>x</title><x:ext xmlns:x=\"urn:x\">{open}{close}</x:ext></item>"),
            $"""<?xml version="1.0"?><feed xmlns="http://www.w3.org/2005/Atom"><title>T</title><entry><title>x</title><x:ext xmlns:x="urn:x">{open}{close}</x:ext></entry></feed>""",
            $"""<?xml version="1.0"?><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns="http://purl.org/rss/1.0/"><channel><title>T</title></channel><item><title>x</title><x:ext xmlns:x="urn:x">{open}{close}</x:ext></item></rdf:RDF>""",
            $"""<?xml version="1.0"?><feed xmlns="http://www.w3.org/2005/Atom"><title>T</title><entry><title>x</title><content type="xhtml"><div xmlns="http://www.w3.org/1999/xhtml">{open}{close}</div></content></entry></feed>""",
            $"""<?xml version="1.0"?><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns="http://purl.org/rss/1.0/"><channel><title>T</title></channel><item><title>x</title><description>{open}{close}</description></item></rdf:RDF>""",
            // The elements an RSS item reads as text: their inner XML is read whole.
            $"""<?xml version="1.0"?><rss version="2.0" xmlns:content="http://purl.org/rss/1.0/modules/content/"><channel><title>T</title><item><title>x</title><content:encoded>{open}{close}</content:encoded></item></channel></rss>""",
            $"""<?xml version="1.0"?><rss version="2.0" xmlns:dc="http://purl.org/dc/elements/1.1/"><channel><title>T</title><item><title>x</title><dc:creator>{open}{close}</dc:creator></item></channel></rss>""",
            """{"version":"https://jsonfeed.org/version/1.1","items":[{"id":"1","content_html":""" + string.Concat(Enumerable.Repeat("[", depth)) + "}]}",
        };

        foreach (var document in documents)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _ = Parse(document); // a feed or null
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{document[..120]}: {watch.Elapsed}");
        }
    }
}
