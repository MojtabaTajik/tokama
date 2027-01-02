using System.Net;
using System.Xml.Linq;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Probe;

namespace Tokama.Tests.Shared.Web;

public sealed class WebShellTests(TestDb db) : IClassFixture<TestDb>
{
    [Fact]
    public async Task Responses_carry_the_security_headers()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/signin", TestContext.Current.CancellationToken);

        var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.StartsWith("default-src 'none'; ", csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("strict-origin-when-cross-origin", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("camera=(), microphone=(), geolocation=()", Assert.Single(response.Headers.GetValues("Permissions-Policy")));
    }

    [Fact]
    public async Task Inter_font_is_served_with_the_immutable_cache_header()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/_content/Tokama/shared/fonts/inter-variable-4.1.woff2", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cache = response.Headers.CacheControl?.ToString();
        Assert.Contains("immutable", cache, StringComparison.Ordinal);
        Assert.Contains("max-age=31536000", cache, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mascot_file_is_served_as_svg()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/_content/Tokama/shared/mascot.svg", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/svg+xml", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_manifest_for_the_home_screen_is_served_signed_out()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/_content/Tokama/shared/manifest.webmanifest", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/manifest+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Mascot_paints_no_element_through_use()
    {
        // iPad Safari painted the head black, the default fill, when it was drawn through <use>.
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var svg = XDocument.Parse(await client.GetStringAsync("/_content/Tokama/shared/mascot.svg", TestContext.Current.CancellationToken));
        XNamespace ns = "http://www.w3.org/2000/svg";

        Assert.DoesNotContain(svg.Descendants(ns + "use"), use => !use.Ancestors(ns + "clipPath").Any());
    }

    [Fact]
    public async Task Unknown_path_gives_404_with_the_error_page()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/no-such-page", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Page not found", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Post_to_an_unknown_path_gives_404_with_the_error_page()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/no-such-page", new StringContent(""), TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Page not found", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Post_endpoint_that_throws_gives_500_with_the_error_page()
    {
        await using var app = await TestHosts.StartWebAsync(db.ConnectionString, null, new ProbeFeature());
        using var client = TestHosts.Client(app, signedIn: true);

        var response = await client.PostAsync("/probe/throw", new StringContent(""), TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Something went wrong", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task First_client_of_a_new_factory_uses_https()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/signin", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https", response.RequestMessage!.RequestUri!.Scheme);
    }
}
