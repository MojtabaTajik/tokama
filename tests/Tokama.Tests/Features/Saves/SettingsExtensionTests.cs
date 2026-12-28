using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Versioning;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary><c>/settings/extension</c>: the one page that shows a secret, and where the extension comes from.</summary>
public sealed partial class SettingsExtensionTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _page = "/settings/extension";
    private const string _connect = _page + "?handler=connect";
    private const string _planted = "tks_PLANTEDPLANTEDPLANTEDPLANTEDPLANTEDPLANTED1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_code_is_in_the_answer_to_connect_and_nowhere_else()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        var before = await SavesPageKit.GetAsync(session, _page);
        Assert.DoesNotContain("data-connection-text", before, StringComparison.Ordinal);
        Assert.DoesNotContain("data-extension-block", before, StringComparison.Ordinal);
        Assert.DoesNotContain("Sign out everywhere", before, StringComparison.Ordinal);

        using var response = await SignInTestClient.PostFormAsync(session, _connect, before);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // This Tokama's address as the server sees it, "#" and the code.
        var text = Regex.Match(Assert.Single(Codes(html)), "^https?://[^/#]+/#(tks_[A-Za-z0-9_-]{43})$");
        Assert.True(text.Success);
        var code = text.Groups[1].Value;
        Assert.Contains("works once, within 15 minutes", html, StringComparison.Ordinal);
        // While the text is shown: no install card, and no second text.
        Assert.DoesNotContain("Get the extension", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Connect a browser<", html, StringComparison.Ordinal);
        Assert.Single(html.Split(code).Skip(1));
        Assert.DoesNotContain(code, response.Headers.ToString(), StringComparison.Ordinal);

        // The extension trades the code of the page for one of its own, which no page shows.
        using var pasted = h.Client(code);
        using var connected = await pasted.PostAsJsonAsync("/api/saves/connection", new { }, Ct);
        var kept = (await connected.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString()!;
        using var extension = h.Client(kept);
        await SaveHarness.ReadAsync(await SaveHarness.PostAsync(extension, SaveHarness.Page("https://example.org/a")), HttpStatusCode.Created);

        var after = await SavesPageKit.GetAsync(session, _page);
        Assert.DoesNotContain(code, after, StringComparison.Ordinal);
        Assert.DoesNotContain(kept, after, StringComparison.Ordinal);
        Assert.DoesNotContain("data-connection-text", after, StringComparison.Ordinal);
        Assert.Contains("Connected today", after, StringComparison.Ordinal);
        Assert.Contains("Sign out everywhere", after, StringComparison.Ordinal);
        Assert.Contains("Last save 1 min ago", after, StringComparison.Ordinal);
        Assert.Contains("action=\"" + _connect + "\"", after, StringComparison.Ordinal);
        Assert.Single(await h.TokensAsync(t => t.ListAsync(Ct)));
    }

    [Fact]
    public async Task No_request_can_put_text_into_the_code_element_or_make_a_code_without_the_antiforgery_check()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        var query = $"&code={_planted}&Code={_planted}&data-extension-token={_planted}";

        using var forged = await session.PostAsync(_connect, new FormUrlEncodedContent([]), Ct);
        var got = await SavesPageKit.GetAsync(session, _connect + query);

        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Empty(await h.TokensAsync(t => t.ListAsync(Ct)));
        // The page's own forms may echo the query, encoded, inside an address; no element takes it.
        Assert.Empty(Codes(got));
        Assert.DoesNotContain("value=\"tks_", got, StringComparison.Ordinal);

        using var posted = await SignInTestClient.PostFormAsync(
            session, _connect + query, got, ("Code", _planted), ("code", _planted), ("data-extension-token", _planted));
        var html = await posted.Content.ReadAsStringAsync(Ct);

        Assert.NotEqual(_planted, Assert.Single(Codes(html)));
        Assert.DoesNotContain("value=\"" + _planted, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_ends_the_browser_and_five_is_the_most()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        // A code becomes a browser when its extension connects with it; until then the next code replaces it.
        async Task<string> ConnectAsync()
        {
            var code = await h.CreateTokenAsync();
            await h.ConnectTokensAsync();
            return code;
        }

        var token = await ConnectAsync();
        for (var i = 0; i < 3; i++)
        {
            await ConnectAsync();
        }

        await h.CreateUnusedTokenAsync();
        var oneLeft = await SavesPageKit.GetAsync(session, _page);
        Assert.Contains("action=\"" + _connect + "\"", oneLeft, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"button\" disabled", oneLeft, StringComparison.Ordinal);
        await ConnectAsync();

        var full = await SavesPageKit.GetAsync(session, _page);
        Assert.Contains("type=\"button\" disabled", full, StringComparison.Ordinal);
        Assert.Contains("Five browsers are connected", full, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=connect", full, StringComparison.Ordinal);

        var oldest = (await h.TokensAsync(t => t.ListAsync(Ct)))[^1].Id;
        var form = ("browserId", oldest.ToString(CultureInfo.InvariantCulture));
        using var own = await SignInTestClient.PostFormAsync(session, _page + "?handler=remove", full, form);

        Assert.Equal(_page + "?removed=1", own.Headers.Location!.OriginalString);
        using var extension = h.Client(token);
        using var refused = await SaveHarness.PostAsync(extension, SaveHarness.Page("https://example.org/a"));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("Removed. That browser can’t save any more.", await SavesPageKit.GetAsync(session, _page + "?removed=1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_connect_replaces_the_unused_code_and_no_other_row()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);

        async Task<string> ConnectAsync()
        {
            using var response = await SignInTestClient.PostFormAsync(session, _connect, await SavesPageKit.GetAsync(session, _page));
            return await response.Content.ReadAsStringAsync(Ct);
        }

        // A browser with a name, one with a system only, neither with a save, and one with a save and no name.
        await h.CreateTokenAsync();
        await h.ConnectTokensAsync();
        await h.CreateTokenAsync();
        await using (var context = db.NewContext())
        {
            await context.ExtensionTokens.Where(t => t.Browser == null)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.System, ExtensionSystem.Linux), Ct);
        }

        using var saver = h.Client(await h.CreateTokenAsync());
        await SaveHarness.ReadAsync(await SaveHarness.PostAsync(saver, SaveHarness.Page("https://example.org/a")), HttpStatusCode.Created);
        var kept = (await h.TokensAsync(t => t.ListAsync(Ct))).Select(t => t.Id).ToList();

        await ConnectAsync();
        var first = (await h.TokensAsync(t => t.ListAsync(Ct))).Select(t => t.Id).Except(kept).Single();
        var html = WebUtility.HtmlDecode(await ConnectAsync());

        var rows = await h.TokensAsync(t => t.ListAsync(Ct));
        Assert.Equal(4, rows.Count);
        Assert.Empty(kept.Except(rows.Select(r => r.Id)));
        Assert.DoesNotContain(rows, r => r.Id == first);
        Assert.Single(Regex.Matches(html, "<span class=\"row__title\">Text made today</span>"));
        Assert.Contains("<span>Not used yet</span>", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Remove the text made today\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connect_that_waited_for_sign_out_everywhere_makes_no_code()
    {
        // The sign-out lands after the session check and before the stamp is read under the lock.
        var signOut = new SignOutBeforeTheLock(db.ConnectionString);
        await using var factory = new TokamaWebFactory(
            db.ConnectionString,
            signIn: TestSignIn.Cookie,
            clockStart: TestNames.Now,
            testServices: services => services.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(signOut)));
        using var session = factory.CreateSignInClient();
        await SignInTestClient.SignInAsAsync(session);
        var page = await SavesPageKit.GetAsync(session, _page);
        signOut.Armed = true;

        using var response = await SignInTestClient.PostFormAsync(session, _connect, page);

        Assert.False(signOut.Armed);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/signin", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        await using var context = db.NewContext();
        Assert.False(await context.ExtensionTokens.AnyAsync(Ct));
    }

    [Fact]
    public async Task The_install_card_is_first_until_a_browser_is_connected_and_last_after()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);

        async Task<string> PageAsync() => WebUtility.HtmlDecode(await SavesPageKit.GetAsync(session, _page));

        var none = await PageAsync();
        // A text that nobody used is no connected browser.
        await h.CreateUnusedTokenAsync();
        var unused = await PageAsync();
        await h.CreateTokenAsync();
        var one = await PageAsync();

        foreach (var html in new[] { none, unused })
        {
            Assert.True(html.IndexOf("Get the extension", StringComparison.Ordinal) < html.IndexOf("Connected browsers", StringComparison.Ordinal));
            Assert.Contains("class=\"button button--primary\" type=\"submit\">Connect a browser<", html, StringComparison.Ordinal);
            Assert.DoesNotContain("for another browser", html, StringComparison.Ordinal);
            // With no store link the folder is the only way to the extension, so it is open.
            Assert.Contains("<details class=\"disclosure\" open=\"open\">", html, StringComparison.Ordinal);
            Assert.Contains("<span>Install it from a folder</span>", html, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Get the extension", one, StringComparison.Ordinal);
        Assert.True(one.IndexOf("Connected browsers", StringComparison.Ordinal) < one.IndexOf("The extension for another browser", StringComparison.Ordinal));
        Assert.Contains("class=\"button\" type=\"submit\">Connect a browser<", one, StringComparison.Ordinal);
        foreach (var said in new[]
        {
            "It sends the page’s address, title and text to this Tokama, and to nowhere else.",
            "<details class=\"disclosure\">",
            "<span>Install it from a folder</span>",
            "Unzip it, and keep the folder",
            "choose the folder.",
            "put its files in the same folder and reload the extension on <code>chrome://extensions</code>. From another folder Chrome sees a new extension that isn’t connected.",
            "Tokama makes a text to paste into the extension. It works in any browser that can reach this Tokama.",
        })
        {
            Assert.Contains(said, one, StringComparison.Ordinal);
        }

        // A development build has no zip of its own: the list of releases.
        Assert.Contains($"href=\"{SourceRepo.Url}/releases\"", one, StringComparison.Ordinal);
        // The store's address is not known yet: no button to nowhere.
        Assert.DoesNotContain("Add to Chrome", one, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_empty_Saved_page_leads_to_the_extension_with_one_button()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);

        var html = WebUtility.HtmlDecode(await SavesPageKit.GetAsync(session, "/saved"));

        Assert.Contains("<a class=\"button button--primary\" href=\"/settings/extension\">Get the extension</a>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Connect a browser", html, StringComparison.Ordinal);
    }

    // The clock of the harness stands at TestNames.Now.
    [Theory]
    [InlineData("Europe/Amsterdam")]
    [InlineData("Asia/Kolkata")]
    [InlineData(null)]
    public async Task An_unused_text_says_until_when_it_works_and_is_gone_after_that(string? zone)
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        await using (var context = db.NewContext())
        {
            if (zone is not null)
            {
                context.Schedules.Add(new Schedule
                {
                    TimeZone = zone,
                    Days = [1],
                    Times = [new TimeOnly(7, 0)],
                    NextDueAt = TestNames.Now.AddDays(1),
                    UpdatedAt = TestNames.Now,
                });
                await context.SaveChangesAsync(Ct);
            }
        }

        await h.CreateUnusedTokenAsync();
        var until = TimeZoneInfo.ConvertTime(h.Factory.Clock.GetUtcNow() + TimeSpan.FromMinutes(15), TimeZoneInfo.FindSystemTimeZoneById(zone ?? "UTC"));
        var said = until.ToString("HH:mm", CultureInfo.InvariantCulture) + (zone is null ? " UTC" : "");

        Assert.Contains($"<span>Works until {said}</span>", await SavesPageKit.GetAsync(session, _page), StringComparison.Ordinal);

        h.Factory.Clock.Advance(TimeSpan.FromMinutes(15));
        var html = await SavesPageKit.GetAsync(session, _page);

        Assert.DoesNotContain("Text made", html, StringComparison.Ordinal);
        Assert.Contains("No browser is connected yet.", html, StringComparison.Ordinal);
        await using var after = db.NewContext();
        Assert.False(await after.ExtensionTokens.AnyAsync(Ct));
    }

    private sealed class SignOutBeforeTheLock(string connectionString) : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.StartsWith("UPDATE account", StringComparison.Ordinal))
            {
                Armed = false;
                await using var context = new TestContexts(connectionString).CreateDbContext();
                Assert.Equal(1, await context.Accounts
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.SessionStamp, "another stamp"), cancellationToken));
            }

            return result;
        }
    }

    private static string[] Codes(string html) => [.. CodeElement().Matches(html).Select(m => m.Groups[1].Value)];

    [GeneratedRegex("""value="([^"]*)" data-connection-text""")]
    private static partial Regex CodeElement();
}
