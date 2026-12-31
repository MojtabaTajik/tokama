using System.Net;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Probe;

namespace Tokama.Tests.Shared.Web;

public sealed class CacheHeaderTests(TestDb db) : IClassFixture<TestDb>
{
    [Fact]
    public async Task Signed_in_404_at_a_static_looking_path_is_no_store()
    {
        await using var app = await TestHosts.StartWebAsync(db.ConnectionString, null, new ProbeFeature());
        using var client = TestHosts.Client(app, signedIn: true);

        var response = await client.GetAsync("/a8f3/x.css", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("probe-slot-b", html, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("GET", "/probe/whoami", "42", HttpStatusCode.OK)]
    [InlineData("GET", "/no-such-page", null, HttpStatusCode.NotFound)]
    [InlineData("GET", "/probe/form", "42", HttpStatusCode.OK)]
    [InlineData("POST", "/probe/throw", "42", HttpStatusCode.InternalServerError)]
    public async Task Dynamic_responses_are_no_store(string method, string path, string? user, HttpStatusCode expected)
    {
        await using var app = await TestHosts.StartWebAsync(db.ConnectionString, null, new ProbeFeature());
        using var client = TestHosts.Client(app, signedIn: user is not null);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = new StringContent("");
        }

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Handler_that_sets_cache_control_keeps_it()
    {
        await using var app = await TestHosts.StartWebAsync(db.ConnectionString, null, new ProbeFeature());
        using var client = TestHosts.Client(app, signedIn: true);

        var response = await client.GetAsync("/probe/cacheable", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=60", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Versioned_static_file_and_bundle_are_immutable()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();
        var page = await client.GetStringAsync("/signin", TestContext.Current.CancellationToken);
        var href = System.Text.RegularExpressions.Regex.Match(page, "href=\"(/styles/[0-9a-f]{16}/app\\.css)\"").Groups[1].Value;

        var font = await client.GetAsync("/_content/Tokama/shared/fonts/inter-variable-4.1.woff2", TestContext.Current.CancellationToken);
        var paper = await client.GetAsync("/_content/Tokama/shared/paper/paper-light-1.webp", TestContext.Current.CancellationToken);
        var bundle = await client.GetAsync(href, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, font.StatusCode);
        Assert.Equal("public, max-age=31536000, immutable", font.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, paper.StatusCode);
        Assert.Equal("public, max-age=31536000, immutable", paper.Headers.CacheControl?.ToString());
        Assert.Equal("public, max-age=31536000, immutable", bundle.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Error_page_is_no_store_even_when_the_handler_set_a_public_cache_control()
    {
        await using var app = await TestHosts.StartWebAsync(db.ConnectionString, null, new ProbeFeature());
        using var client = TestHosts.Client(app, signedIn: true);

        var response = await client.GetAsync("/probe/cacheable-not-found", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("probe-slot-b", html, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Unknown_bundle_hash_is_404_and_no_store()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/styles/0000000000000000/app.css", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Unversioned_static_file_is_revalidated_not_immutable()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/_content/Tokama/shared/licenses/OFL-Inter.txt", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.NotNull(response.Headers.ETag);
    }
}
