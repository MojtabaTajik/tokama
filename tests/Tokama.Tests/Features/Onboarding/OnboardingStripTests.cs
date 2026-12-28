using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Features.Tags;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Infrastructure.SignInTestClient;
using static Tokama.Tests.Infrastructure.TestNames;

namespace Tokama.Tests.Features.Onboarding;

/// <summary>The setup strip through the real web host, over the rows the other slices own.</summary>
public sealed class OnboardingStripTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _strip = "aside.onboarding";
    private const string _button = "aside.onboarding a.button";
    private const string _title = "aside.onboarding .onboarding__title";
    private const string _key = "/settings/api-key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_user_is_led_from_the_feeds_page_to_the_first_digest()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie, clockStart: Now);
        using var browser = factory.CreateSignInClient();
        await using var context = db.NewContext();
        // The schedule that setup makes.
        context.Schedules.Add(new Schedule
        {
            TimeZone = "UTC",
            Days = [1, 2, 3, 4, 5, 6, 7],
            Times = [new(7, 0)],
            NextDueAt = Now.AddDays(1),
            UpdatedAt = Now,
        });
        await context.SaveChangesAsync(Ct);
        await SignInAsAsync(browser);

        var feeds = await PageAsync(browser, "/feeds");

        Assert.Equal("Welcome to Tokama", feeds.QuerySelector(_title)!.TextContent);
        var feed = new Feed { Url = "https://walk.example/feed", Title = "Walk", NextFetchAt = Now, FetchInterval = TimeSpan.FromHours(1), CreatedAt = Now };
        context.Feeds.Add(feed);
        await context.SaveChangesAsync(Ct);
        context.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = Now });
        await context.SaveChangesAsync(Ct);

        var interests = await FollowAsync(browser, "/feeds", "/interests");
        using var saved = await PostFormAsync(browser, "/interests", interests.DocumentElement.OuterHtml, ("text", "## Topics\n\n### Running\n- [med] Trail running"));
        Assert.Equal("/interests", Location(saved));

        var key = await FollowAsync(browser, "/interests", _key);
        Assert.Null(key.QuerySelector(_button));
        context.ApiKeys.Add(new ApiKey
        {
            Provider = "anthropic",
            Model = "a-model",
            Ciphertext = [1],
            Last4 = "abcd",
            Status = ApiKeyStatus.Valid,
            CheckedAt = Now,
            UpdatedAt = Now,
        });
        await context.SaveChangesAsync(Ct);

        var today = await FollowAsync(browser, _key, "/today");

        Assert.StartsWith("Your first digest arrives", today.QuerySelector("h1")!.TextContent.Trim(), StringComparison.Ordinal);
        Assert.Single(today.QuerySelectorAll("form[action='/digests/run-now']"));
        Assert.Null(today.QuerySelector(_strip));
    }

    [Fact]
    public async Task Choosing_a_tag_completes_the_feeds_step_also_on_its_own_page()
    {
        await using var factory = new TokamaWebFactory(
            db.ConnectionString, signIn: TestSignIn.Cookie, clockStart: Now, testServices: TestTags.Catalog([TestTags.Tag("walks", "Walks")]));
        using var browser = factory.CreateSignInClient();
        await SignInAsAsync(browser);
        var picker = await PageAsync(browser, "/feeds/tags");

        using var chosen = await PostFormAsync(browser, "/feeds/tags", picker.DocumentElement.OuterHtml, ("keys", "walks"));
        var page = await PageAsync(browser, "/feeds/tags");

        Assert.Equal("/feeds", Location(chosen));
        Assert.Equal("Add as many as you like, then continue.", page.QuerySelector($"{_strip} .page__note")!.TextContent);
        Assert.Equal("/interests", page.QuerySelector(_button)!.GetAttribute("href"));
        Assert.Single(page.QuerySelectorAll($"{_strip} .onboarding__step--done"));
    }

    [Theory]
    [InlineData(false, false, null, "/feeds", "Welcome to Tokama", "Three short steps to your first digest. Start with what you read.", null, 0)]
    [InlineData(false, false, null, "/feeds/import", "Welcome to Tokama", "Three short steps to your first digest. Start with what you read.", null, 0)]
    [InlineData(false, false, null, _key, "Welcome to Tokama", "Paste your key and save it.", null, 0)]
    [InlineData(true, false, null, "/feeds", "Three steps to your first digest", "Add as many as you like, then continue.", "/interests", 1)]
    [InlineData(true, false, null, "/interests", "Three steps to your first digest", "Make the list yours, then save it.", null, 1)]
    [InlineData(false, true, null, "/interests", "Three steps to your first digest", "You can change the list at any time.", "/feeds", 1)]
    [InlineData(false, true, null, "/feeds", "Three steps to your first digest", "Tokama needs at least one feed to read.", null, 1)]
    [InlineData(true, true, null, "/feeds", "Three steps to your first digest", "Add as many as you like, then continue.", _key, 2)]
    [InlineData(true, true, null, _key, "Three steps to your first digest", "Last step. Paste your key and you’re set.", null, 2)]
    [InlineData(true, true, "refused", _key, "Three steps to your first digest", "Last step. Paste your key and you’re set.", null, 2)]
    [InlineData(false, false, "saved", _key, "Three steps to your first digest", "Your key works. Now the rest.", "/feeds", 1)]
    [InlineData(true, true, "saved", _key, "You’re set", "Your first digest will be on Today.", "/today", 3)]
    [InlineData(true, true, "saved", "/feeds", "You’re set", "Your first digest will be on Today.", "/today", 3)]
    public async Task The_strip_says_where_the_reader_is_and_what_comes_next(
        bool feed, bool interests, string? key, string path, string title, string help, string? next, int done)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        // The schedule runs overnight: a run that only said what was missing keeps the strip.
        await reader.DigestAsync(DigestStatus.Skipped, "no_key");
        if (feed)
        {
            await reader.FeedAsync();
        }

        if (interests)
        {
            await InterestsAsync(reader);
        }

        if (key is not null)
        {
            await KeyAsync(reader, key == "saved");
        }

        var page = await reader.GetAsync(path);

        Assert.Equal(title, page.TextOf(_title));
        Assert.Equal(help, page.TextOf($"{_strip} .page__note"));
        Assert.Equal(next, page.Document.QuerySelector(_button)?.GetAttribute("href"));
        Assert.Equal(done, page.Count($"{_strip} .onboarding__step--done"));
        Assert.Equal(1, page.Count($"{_strip} [aria-current='step']"));
    }

    [Fact]
    public async Task The_strip_is_on_the_step_pages_only_and_until_the_first_digest()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        foreach (var path in new[] { "/today", "/settings/schedule", "/settings/account" })
        {
            Assert.Equal(0, (await reader.GetAsync(path)).Count(_strip));
        }

        await using (var factory = new TokamaWebFactory(db.ConnectionString))
        {
            using var client = factory.CreateSignedInClient();
            using var unknown = await client.GetAsync("/feeds/nope", Ct);
            Assert.DoesNotContain("onboarding__", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await using (var off = new TokamaWebFactory(
            db.ConnectionString, new Dictionary<string, string?> { ["Onboarding:Enabled"] = "false" }))
        {
            using var client = off.CreateSignedInClient();
            Assert.Null((await PageAsync(client, "/feeds")).QuerySelector(_strip));
        }

        Assert.Equal(1, (await reader.GetAsync("/feeds")).Count(_strip));
        await reader.DigestAsync();
        // A key that is refused later brings no "first digest" words back to an old reader.
        await KeyAsync(reader, valid: false);

        Assert.Equal(0, (await reader.GetAsync("/feeds")).Count(_strip));
    }

    private static Task InterestsAsync(DigestPageSeed reader) => reader.SqlAsync(
        $"INSERT INTO interests (text, saved_at) VALUES ('- Running', {DigestPageSeed.Now})");

    private static Task KeyAsync(DigestPageSeed reader, bool valid)
    {
        var status = valid ? "valid" : "invalid";
        var reason = valid ? null : "refused";
        return reader.SqlAsync(
            $"INSERT INTO api_keys (id, provider, model, ciphertext, last4, status, invalid_reason, checked_at, updated_at) VALUES (1, 'anthropic', 'a-model', '\\x01', 'abcd', {status}, {reason}, {DigestPageSeed.Now}, {DigestPageSeed.Now})");
    }

    private static async Task<IHtmlDocument> PageAsync(HttpClient client, string path) =>
        new HtmlParser().ParseDocument(await client.GetStringAsync(path, Ct));

    /// <summary>Opens <paramref name="from"/>, follows the strip's button and returns the page it leads to.</summary>
    private static async Task<IHtmlDocument> FollowAsync(HttpClient client, string from, string to)
    {
        var href = (await PageAsync(client, from)).QuerySelector(_button)!.GetAttribute("href")!;
        Assert.Equal(to, href);
        return await PageAsync(client, href);
    }
}
