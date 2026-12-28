using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.ApiKeys;

/// <summary>The page at its boundary: a request in, a response and database rows out. The provider is a stub.</summary>
public sealed partial class ApiKeysPageTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _page = ApiKeyWebHarness.Page;
    private const string _key = "sk-ant-api03-CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC-7e3b";
    private const string _old = "sk-ant-api03-OLDOLDOLDOLDOLDOLDOLDOLDOLDOLDO-0a0a";
    private const string _modelsUrl = "https://api.anthropic.com/v1/models";

    private static string Email() => $"{Guid.NewGuid():N}@example.test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> TextAsync(HttpClient client, string path) =>
        await ApiKeyWebHarness.TextAsync(await client.GetAsync(path, Ct));

    [Fact]
    public async Task A_valid_key_is_saved_encrypted_and_the_page_confirms_it()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedScheduleAsync(db, "Europe/Amsterdam", new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero));
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);

        var response = await ApiKeyWebHarness.PostSaveAsync(client, $"  {_key}  ");
        var row = await ApiKeyRows.ReadAsync(db);
        var saved = await TextAsync(client, $"{_page}?saved=1");
        web.Clock.Advance(TimeSpan.FromMinutes(6));
        var stale = await TextAsync(client, $"{_page}?saved=1");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"{_page}?saved=1", response.Headers.Location?.OriginalString);
        Assert.Equal("anthropic", row!.Provider);
        Assert.Equal("claude-sonnet-5-6", row.Model);
        Assert.Equal(ApiKeyStatus.Valid, row.Status);
        Assert.Null(row.InvalidReason);
        Assert.Equal("7e3b", row.Last4);
        Assert.Equal(ApiKeyRows.Noon, row.CheckedAt);
        Assert.Equal(ApiKeyRows.Noon, row.UpdatedAt);
        var request = Assert.Single(web.Handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(_modelsUrl, request.Uri.GetLeftPart(UriPartial.Path));
        Assert.Contains("Saved. Anthropic accepted the key.", saved, StringComparison.Ordinal);
        Assert.Contains("Claude key ending in <span class=\"u-nowrap\">…7e3b</span>", saved, StringComparison.Ordinal);
        Assert.Contains("Checked with Anthropic just now. Your next digest uses it.", saved, StringComparison.Ordinal);
        Assert.Contains("Digests are ranked with Claude Sonnet 5.6. That is the model name on your Anthropic bill.", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("Saved. Anthropic accepted", stale, StringComparison.Ordinal);
        Assert.Contains("Your key is working", stale, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_working_card_adds_up_every_digest_of_the_reader_by_month()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _old);
        var december = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        Task SeedAsync(DigestStatus status, DateTimeOffset started, decimal cost) =>
            ApiKeyRows.SeedDigestAsync(db, status, started, started, cost);
        await SeedAsync(DigestStatus.Ok, december, 1.00m);
        await SeedAsync(DigestStatus.Failed, december.AddDays(3), 0.20m);
        await SeedAsync(DigestStatus.Skipped, december.AddDays(4), 0.03m);
        await SeedAsync(DigestStatus.Ok, december.AddSeconds(-1), 2.00m);
        await SeedAsync(DigestStatus.Failed, december.AddMonths(-1), 0.50m);
        await SeedAsync(DigestStatus.Ok, december.AddMonths(-1).AddSeconds(-1), 70m);
        await using var web = ApiKeyWebHarness.Create(db, []);
        using var client = web.Client(userId);

        var page = await TextAsync(client, _page);

        Assert.Equal(
            "Digests cost about $1.23 so far in December, and $2.50 in November. Your Anthropic bill has the exact amount.",
            Assert.Single(SpendLine().Matches(page)).Value);
    }

    [GeneratedRegex("Digests cost[^<]*")]
    private static partial Regex SpendLine();

    [Theory]
    [InlineData("refused", false)]
    [InlineData("refused", true)]
    [InlineData("unreachable", false)]
    [InlineData("unreachable", true)]
    [InlineData("shape", false)]
    [InlineData("shape", true)]
    public async Task A_key_that_fails_is_never_stored_and_the_old_key_stays(string failure, bool hasKey)
    {
        var userId = TestOwner.Id;
        if (hasKey)
        {
            await ApiKeyRows.SeedAsync(db, _old);
        }

        var before = await ApiKeyRows.ReadAsync(db);
        StubStep step = failure == "unreachable" ? StubStep.NetworkFailure() : StubStep.Respond("keycheck-invalid-key");
        await using var web = ApiKeyWebHarness.Create(db, [step]);
        using var client = web.Client(userId, follow: false);

        var response = await ApiKeyWebHarness.PostSaveAsync(client, failure == "shape" ? "too short" : _key);
        var text = await ApiKeyWebHarness.TextAsync(response);
        var after = await ApiKeyRows.ReadAsync(db);

        var expected = failure switch
        {
            "refused" => "This key was refused by Anthropic. Check you copied all of it.",
            "unreachable" => "Couldn’t reach Anthropic to check the key. Try again in a minute.",
            _ => "That doesn’t look like an API key. Paste the whole key, with no spaces.",
        };
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Equal(hasKey, text.Contains("Your current key is still in use.", StringComparison.Ordinal));
        Assert.Equal(failure == "shape" ? 0 : 1, web.Handler.Requests.Count);
        var input = KeyInputRegex().Match(text).Value;
        Assert.Contains("value=\"\"", input, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", input, StringComparison.Ordinal);
        Assert.DoesNotContain(_key, text, StringComparison.Ordinal);
        if (hasKey)
        {
            Assert.Equal(before!.Ciphertext, after!.Ciphertext);
            Assert.Equal(before.UpdatedAt, after.UpdatedAt);
            Assert.Equal(ApiKeyStatus.Valid, after.Status);
            Assert.Contains("Replace key", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(after);
            Assert.Contains("Get a key in three steps", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_failed_save_over_a_stopped_key_does_not_say_it_is_in_use()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _old, ApiKeyStatus.Invalid, ApiKeyInvalidReason.Refused);
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);

        var text = await ApiKeyWebHarness.TextAsync(await ApiKeyWebHarness.PostSaveAsync(client, "too short"));

        Assert.Contains("Your key stopped working", text, StringComparison.Ordinal);
        Assert.Contains("That doesn’t look like an API key.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Your current key is still in use.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_in_the_query_string_is_never_read_or_stored()
    {
        var userId = TestOwner.Id;
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);
        var token = await ApiKeyWebHarness.TokenAsync(client);

        var response = await client.PostAsync(
            $"{_page}?handler=Save&key={_key}", new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), Ct);
        var text = await ApiKeyWebHarness.TextAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("That doesn’t look like an API key.", text, StringComparison.Ordinal);
        Assert.Null(await ApiKeyRows.ReadAsync(db));
        Assert.Empty(web.Handler.Requests);
    }

    [Fact]
    public async Task A_signed_out_request_goes_to_sign_in()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie);
        using var client = factory.CreateSignInClient();

        var response = await client.GetAsync(_page, Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/signin?returnUrl=%2Fsettings%2Fapi-key", response.Headers.Location?.OriginalString);
    }

    /// <summary>The whole web host with the real cookie: the page, its place in the menu and its amber dot.</summary>
    [Fact]
    public async Task Signed_in_with_the_session_cookie_the_settings_menu_has_the_page_and_its_dot()
    {
        var email = Email();
        await using var factory = new TokamaWebFactory(
            db.ConnectionString, signIn: TestSignIn.Cookie, clockStart: TestNames.Now);
        using var browser = factory.CreateSignInClient();
        await SignInTestClient.SignInAsAsync(browser);

        var html = await TextAsync(browser, _page);

        var menu = SettingsMenuRegex().Match(html).Value;
        Assert.Equal(
            ["/settings/schedule", "/settings/book", _page, "/settings/notifications", "/settings/extension", "/settings/account", "/settings/about"],
            HrefRegex().Matches(menu).Select(m => m.Groups[1].Value));
        Assert.Contains("subnav__flag", menu, StringComparison.Ordinal);
        Assert.Contains("Get a key in three steps", html, StringComparison.Ordinal);
    }

    [GeneratedRegex("href=\"([^\"]+)\"")]
    private static partial Regex HrefRegex();

    [Fact]
    public async Task Last_used_counts_only_successful_digests_that_started_with_this_key()
    {
        var checkedAt = new DateTimeOffset(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _old, checkedAt: checkedAt);
        await ApiKeyRows.SeedScheduleAsync(db, "Europe/Amsterdam", ApiKeyRows.Noon.AddDays(1));
        await ApiKeyRows.SeedDigestAsync(db, DigestStatus.Ok, checkedAt.AddHours(-1), checkedAt.AddHours(-1).AddMinutes(5));
        await ApiKeyRows.SeedDigestAsync(db, DigestStatus.Failed, checkedAt.AddMinutes(30), checkedAt.AddMinutes(35));
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId);

        // A digest before the key was checked and a failed one are no use of it; a successful one after it is.
        var unused = await TextAsync(client, _page);
        await ApiKeyRows.SeedDigestAsync(db, DigestStatus.Ok, checkedAt.AddHours(1), checkedAt.AddHours(1).AddMinutes(2));
        var used = await TextAsync(client, _page);

        Assert.Contains("Last used today at 07:02, for your digest.", used, StringComparison.Ordinal);
        Assert.Contains("Checked with Anthropic today at 06:00.", unused, StringComparison.Ordinal);
        Assert.DoesNotContain("Last used", unused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_schedule_times_are_in_UTC_and_say_so()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _old, checkedAt: new DateTimeOffset(2026, 12, 21, 5, 0, 0, TimeSpan.Zero));
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);

        var text = await TextAsync(web.Client(userId), _page);

        Assert.Contains("Checked with Anthropic today at 05:00 UTC.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_asks_first_then_erases_the_row_and_can_be_repeated()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _old);
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);

        var confirm = await TextAsync(client, $"{_page}?delete=1");
        var stillThere = await ApiKeyRows.ReadAsync(db);
        var deleted = await ApiKeyWebHarness.PostDeleteAsync(client);
        var gone = await ApiKeyRows.ReadAsync(db);
        var again = await ApiKeyWebHarness.PostDeleteAsync(client);
        var empty = await TextAsync(client, _page);

        Assert.Contains("Delete the key ending in <span class=\"u-nowrap\">…0a0a</span>?", confirm, StringComparison.Ordinal);
        Assert.Contains("Digests stop until you save a new key.", confirm, StringComparison.Ordinal);
        Assert.NotNull(stillThere);
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        Assert.Equal(_page, deleted.Headers.Location?.OriginalString);
        Assert.Null(gone);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Contains("Get a key in three steps", empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_get_changes_nothing_and_a_post_without_the_token_is_refused()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _old);
        var before = await ApiKeyRows.ReadAsync(db);
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);
        using var bare = web.Client(userId, follow: false);

        foreach (var path in new[] { "?delete=1", "?replace=1", "?handler=Delete", $"?handler=Save&key={_key}" })
        {
            var response = await client.GetAsync(_page + path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var save = await bare.PostAsync($"{_page}?handler=Save", new FormUrlEncodedContent([new("key", _key)]), Ct);
        var delete = await bare.PostAsync($"{_page}?handler=Delete", new FormUrlEncodedContent([]), Ct);
        var after = await ApiKeyRows.ReadAsync(db);

        Assert.Equal(HttpStatusCode.BadRequest, save.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);
        Assert.Equal(before!.Ciphertext, after!.Ciphertext);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Empty(web.Handler.Requests);
    }

    [Theory]
    [InlineData("claude-haiku-5-5")]
    [InlineData("evil")]
    public async Task A_model_that_is_not_enabled_is_refused_before_any_provider_call(string model)
    {
        var userId = TestOwner.Id;
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);

        var response = await ApiKeyWebHarness.PostSaveAsync(client, _key, model);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await ApiKeyRows.ReadAsync(db));
        Assert.Empty(web.Handler.Requests);
    }

    [Fact]
    public async Task The_key_check_goes_only_to_the_fixed_provider_endpoint()
    {
        await using var server = await LocalHttpServer.StartAsync(app => app.MapFallback(() => "no"));
        var userId = TestOwner.Id;
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);
        var local = server.BaseUrl.AbsoluteUri;

        await ApiKeyWebHarness.PostSaveAsync(
            client, _key, null,
            ("base_url", local), ("baseUrl", local), ("endpoint", local), ("url", local),
            ("provider", "https://evil.example"), ("Ai:Providers:anthropic:BaseUrl", local));

        Assert.All(web.Handler.Requests, r => Assert.Equal(_modelsUrl, r.Uri.GetLeftPart(UriPartial.Path)));
        Assert.NotEmpty(web.Handler.Requests);
        Assert.Equal(0, server.Requests);
        Assert.Equal("anthropic", (await ApiKeyRows.ReadAsync(db))!.Provider);
    }

    [Fact]
    public async Task The_amber_dot_shows_on_settings_pages_while_there_is_no_working_key()
    {
        var userId = TestOwner.Id;
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);
        using var digestHost = TestHosts.BuildDigest(db.ConnectionString);

        var without = await TextAsync(client, "/settings/account");
        await ApiKeyWebHarness.PostSaveAsync(client, _key);
        var working = await TextAsync(client, "/settings/account");
        using (var scope = digestHost.Services.CreateScope())
        {
            var source = scope.ServiceProvider.GetRequiredService<Tokama.Shared.Ai.IApiKeySource>();
            await source.MarkRefusedAsync((await source.GetAsync(Ct))!, Ct);
        }

        var refused = await TextAsync(client, "/settings/account");

        Assert.True(Dot(without));
        Assert.Contains("needs attention", ApiKeyLink(without), StringComparison.Ordinal);
        Assert.False(Dot(working));
        Assert.True(Dot(refused));
        Assert.DoesNotContain("subnav__flag", HeaderNav(without), StringComparison.Ordinal);
    }

    private static bool Dot(string html) => ApiKeyLink(html).Contains("subnav__flag", StringComparison.Ordinal);

    private static string ApiKeyLink(string html) => LinkRegex().Match(SettingsMenuRegex().Match(html).Value).Value;

    private static string HeaderNav(string html) => HeaderNavRegex().Match(html).Value;

    [GeneratedRegex("""<input[^>]*name="key"[^>]*>""")]
    private static partial Regex KeyInputRegex();

    [GeneratedRegex("""<a [^>]*href="/settings/api-key"[^>]*>.*?</a>""", RegexOptions.Singleline)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("""<nav class="subnav".*?</nav>""", RegexOptions.Singleline)]
    private static partial Regex SettingsMenuRegex();

    [GeneratedRegex("""<nav class="nav".*?</nav>""", RegexOptions.Singleline)]
    private static partial Regex HeaderNavRegex();
}
