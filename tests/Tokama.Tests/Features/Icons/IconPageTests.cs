using System.Net;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Icons;

/// <summary>The icon's address, and the two pages that show icons, on the web host.</summary>
public sealed class IconPageTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _version = "0123456789abcdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("png", "image/png")]
    [InlineData("ico", "image/x-icon")]
    [InlineData("jpeg", "image/jpeg")]
    public async Task A_stored_icon_comes_back_as_an_image_that_can_run_nothing(string format, string type)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var file = IconBytes.Png();
        await IconAsync(reader, feed, format, file);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        using var response = await client.GetAsync($"/icons/{feed}/{_version}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(file, await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(type, response.Content.Headers.ContentType?.ToString());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
        var cache = response.Headers.CacheControl!;
        Assert.True(cache.Private);
        Assert.Equal(TimeSpan.FromDays(365), cache.MaxAge);
        Assert.Contains("immutable", cache.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_icon_is_served_for_another_version_or_to_a_signed_out_visitor()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var without = await reader.FeedAsync();
        await IconAsync(reader, feed, "png", IconBytes.Png());
        await reader.SqlAsync($"INSERT INTO feed_icons (feed_id, next_check_at) VALUES ({without}, {DigestPageSeed.Now})");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        using var signedOut = factory.CreateSignInClient();

        foreach (var path in new[] { $"/icons/{feed}/ffffffffffffffff", $"/icons/{without}/{_version}" })
        {
            using var missing = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains("script-src 'self'", Assert.Single(missing.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
            Assert.True(missing.Headers.CacheControl!.NoStore);
        }

        using var refused = await signedOut.GetAsync($"/icons/{feed}/{_version}", Ct);
        Assert.Contains(refused.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Redirect });
    }

    [Fact]
    public async Task The_feeds_page_shows_the_icon_or_the_first_letter_of_the_name()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var withIcon = await reader.FeedAsync("Alpha");
        await reader.FeedAsync("\"<b>bold</b>");
        await reader.FeedAsync("***");
        await IconAsync(reader, withIcon, "png", IconBytes.Png());

        var page = await reader.GetAsync("/feeds");

        var image = Assert.Single(page.Document.QuerySelectorAll("li.row > img.favicon"));
        Assert.Equal($"/icons/{withIcon}/{_version}", image.GetAttribute("src"));
        Assert.Equal("", image.GetAttribute("alt"));
        Assert.Contains("favicon--lg", image.ClassList);
        var letters = page.Document.QuerySelectorAll("li.row > span.favicon--letter");
        Assert.Equal(2, letters.Length);
        Assert.All(letters, l => Assert.Equal("true", l.GetAttribute("aria-hidden")));
        Assert.Equal(["B"], page.Texts("li.row > span.favicon--letter").Where(t => t.Length > 0));
        Assert.Equal(1, page.Count("li.row > span.favicon--letter > svg"));
        Assert.Contains("\"<b>bold</b>", page.Texts(".row__title"));
    }

    [Fact]
    public async Task Picks_earlier_rows_and_read_rows_show_the_icon_of_their_feed()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        await IconAsync(reader, feed, "png", IconBytes.Png());
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        var earlierItem = await reader.ItemAsync(feed, "Earlier");
        var earlier = await reader.PickAsync(older, 1, "Earlier one", p => p.ItemId = earlierItem);
        var digest = await reader.DigestAsync(considered: 2);
        var shownItem = await reader.ItemAsync(feed, "Shown");
        var shown = await reader.PickAsync(digest, 1, "Shown", p => p.ItemId = shownItem);
        var readItem = await reader.ItemAsync(feed, "Read");
        var read = await reader.PickAsync(digest, 2, "Read", p => p.ItemId = readItem);
        await reader.StateAsync(read, read: true);
        var pruned = await reader.PickAsync(digest, 3, "Its article is gone");
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Not picked"));
        await reader.SentAsync(digest, shownItem);

        var page = await reader.GetAsync();

        var address = $"/icons/{feed}/{_version}";
        string? Image(string row) => page.Document.QuerySelector($"{row} img.favicon")?.GetAttribute("src");
        Assert.Equal(address, Image($"#panel-all [data-pick-id='{shown}'] .digest-page-pick__meta"));
        Assert.Equal(address, Image($"#panel-earlier [data-pick-id='{earlier}'] .digest-page__source"));
        Assert.Equal(address, Image($"#panel-read [data-pick-id='{read}'] .digest-page__source"));
        Assert.Equal("T", page.TextOf($"#panel-all [data-pick-id='{pruned}'] .digest-page-pick__meta .favicon--letter"));
        Assert.True(page.Count("#panel-not-picked .row__title") > 0);
        Assert.Equal(0, page.Count("#panel-not-picked .favicon"));
    }

    private static Task IconAsync(DigestPageSeed reader, long feedId, string format, byte[] content) => reader.SqlAsync(
        $"INSERT INTO feed_icons (feed_id, content, format, version, next_check_at) VALUES ({feedId}, {content}, {format}, {_version}, {DigestPageSeed.Now})");
}
