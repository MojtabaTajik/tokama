using System.Net;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>Feed text, model output and addresses are untrusted, and a reader sees only their own digests.</summary>
public sealed class DigestPageSecurityTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _script = "<script>alert(1)</script>";
    private const string _image = "\"><img src=x onerror=alert(1)>";
    private const string _breakout = "</blockquote><script>x</script>";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The only scripts are the two files of the page, and no element or handler came out of a text.</summary>
    private static void AssertInert(TodayPage page)
    {
        Assert.Equal(
            ["/_content/Tokama/features/feedback/feedback.js", "/_content/Tokama/features/digestpage/digest-page.js"],
            page.Document.QuerySelectorAll("script").Select(s => s.GetAttribute("src")));
        Assert.Equal(0, page.Count("main img[src=x], main mark, main b"));
        Assert.DoesNotContain(page.Document.All, e => e.Attributes.Any(a => a.Name.StartsWith("on", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Hostile_feed_text_and_model_output_stay_text()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync(_script + " feed", FeedStatus.Failing);
        await reader.InterestsAndKeyAsync();
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1), tabs: [new("home", _image), new("b", "B")]);
        await reader.PickAsync(older, 1, _breakout + " earlier", p => p.SourceTitle = _image);
        var digest = await reader.DigestAsync(
            headline: _script + " headline", considered: 1, tabs: [new("home", _script + " tab"), new("b", "B")]);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, _script + " item"));
        await reader.PickAsync(digest, 1, _script + " title", p =>
        {
            p.SourceTitle = "evil \u202E source";
            p.Summary = _image + " summary";
            p.Why = _breakout + " why";
            p.Evidence = ["<mark>x</mark> <script>y</script>", "\"wrapped\""];
            p.Rule = "<b>r</b>";
            p.AlsoCovered = [new(_image, _script, "https://a.example/1"), new("", _breakout, "https://a.example/2")];
            p.Author = "AUTHOR-MARKER";
            p.ExceptionalReason = "REASON-MARKER";
        });

        var page = await reader.GetAsync();

        AssertInert(page);
        foreach (var payload in new[] { _script, _image, _breakout, "<mark>", "<b>r</b>" })
        {
            Assert.DoesNotContain(payload, page.Html, StringComparison.Ordinal);
        }

        Assert.Equal(_script + " headline", page.TextOf(".page__lead"));
        Assert.Equal(_script + " title", page.TextOf("#panel-all .digest-page-pick__title"));
        Assert.Equal(_image + " summary", page.TextOf("#panel-all .digest-page-pick__summary"));
        Assert.Equal(["“<mark>x</mark> <script>y</script>”", "“wrapped”"], page.Texts("[data-side-panel] blockquote").Take(2));
        Assert.Equal(_script + " tab", page.Document.QuerySelector("#tab-home bdi")!.TextContent);
        Assert.Equal(_breakout + " earlier", page.TextOf("#panel-earlier .row__title"));
        Assert.Equal(_script + " item", page.TextOf("#panel-not-picked .row__title"));
        Assert.Contains(_script + " feed isn’t updating", page.TextOf(".notice"), StringComparison.Ordinal);
        Assert.Contains("evil \u202E source", page.Texts(".digest-page-pick__meta bdi"));
        Assert.DoesNotContain("AUTHOR-MARKER", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("REASON-MARKER", page.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData(" javascript:alert(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    public async Task An_address_that_is_not_web_is_never_a_link(string address)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        await reader.PickAsync(older, 1, "Earlier title", p =>
        {
            p.Url = address;
            p.AlsoCovered = [new("Also earlier", "t", address)];
        });
        await reader.StateAsync(await reader.PickAsync(older, 2, "Read title", p => p.Url = address), read: true);
        var digest = await reader.DigestAsync(considered: 1);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Left out title", address + "#left-out")); // not the one the pick names
        await reader.PickAsync(digest, 1, "Pick title", p =>
        {
            p.Url = address;
            p.AlsoCovered = [new("Also source", "t", address)];
        });

        var page = await reader.GetAsync();

        Assert.DoesNotContain(
            page.Document.QuerySelectorAll("a").Select(a => a.GetAttribute("href")!),
            href => href.Contains("script:", StringComparison.OrdinalIgnoreCase) || href.Contains("data:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, page.Count("article a:not([href^='/signin']), [data-side-panel] a:not([href^='/signin']), .rows a:not([href^='/signin'])"));
        Assert.Equal("Pick title", page.TextOf("#panel-all .digest-page-pick__title"));
        Assert.Contains("Also source", page.Texts("[data-side-panel] bdi"));
        Assert.Contains("Also earlier", page.Texts("[data-side-panel] bdi"));
        Assert.Equal(["Earlier title"], page.Texts("#panel-earlier .row__title"));
        Assert.Equal(["Read title"], page.Texts("#panel-read .row__title"));
        Assert.Equal(["Left out title"], page.Texts("#panel-not-picked .row__title"));
    }

    [Fact]
    public async Task A_web_link_opens_apart_and_tells_the_site_nothing()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "A pick", p => p.Url = "HTTPS://Site.example/a b");

        var page = (await reader.GetAsync()).Document;

        foreach (var selector in new[] { "article h2 a", "[data-side-panel] a[data-open]" })
        {
            var link = page.QuerySelector(selector)!;
            Assert.Equal("https://site.example/a%20b", link.GetAttribute("href"));
            Assert.Equal("_blank", link.GetAttribute("target"));
            Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        }
    }

    [Fact]
    public async Task A_hostile_tab_key_never_becomes_an_id()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync(tabs:
            [new("home", "Home"), new("x\" onclick=\"alert(1)", "Bad"), new("earlier", "Fake"), new("travel", "Travel")]);
        await reader.PickAsync(digest, 1, "A pick");
        await reader.PickAsync(await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1)), 1, "Earlier one");

        var page = await reader.GetAsync();

        AssertInert(page);
        Assert.Equal(["all", "home", "travel", "earlier"], page.Tabs);
        Assert.Equal(1, page.Count("#tab-earlier"));
    }

    [Fact]
    public async Task The_page_keeps_the_strict_headers_and_no_inline_style_or_script()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "A pick");

        var page = await reader.GetAsync();

        Assert.Equal(
            "default-src 'none'; img-src 'self' data:; style-src 'self'; script-src 'self'; font-src 'self'; " +
            "connect-src 'self'; manifest-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'",
            page.Response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(page.Response.Headers.CacheControl?.NoStore);
        Assert.Equal(0, page.Count("[style], style"));
        AssertInert(page);
    }

    [Fact]
    public void The_slice_builds_no_markup_by_hand()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Tokama.sln")))
        {
            folder = folder.Parent;
        }

        var files = Directory.GetFiles(Path.Combine(folder!.FullName, "src/Tokama/Features/DigestPage"));
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var api in new[] { "Html.Raw", "HtmlString", "IHtmlContent", "MarkupString", "@:" })
            {
                Assert.False(text.Contains(api, StringComparison.Ordinal), $"{file} uses {api}");
            }
        }
    }

    [Fact]
    public async Task Today_needs_a_signed_in_reader_and_is_their_home()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie);
        using var anonymous = factory.CreateSignInClient();
        await using var signedInHost = new TokamaWebFactory(db.ConnectionString);
        using var signedIn = signedInHost.CreateSignInClient();
        signedIn.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        await using var off = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["DigestPage:Enabled"] = "false" });
        using var offClient = off.CreateSignedInClient();

        var challenged = await anonymous.GetAsync("/today", Ct);
        var home = await signedIn.GetAsync("/", Ct);
        var disabled = await offClient.GetAsync("/today", Ct);

        Assert.Equal(HttpStatusCode.Redirect, challenged.StatusCode);
        Assert.StartsWith("/signin", challenged.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("/today", home.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
    }
}
