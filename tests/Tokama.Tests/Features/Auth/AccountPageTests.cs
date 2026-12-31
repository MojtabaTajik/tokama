using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tokama.Features.Auth;
using Tokama.Shared.Data;
using Tokama.Tests.Features.Saves;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Auth.AuthTestKit;
using static Tokama.Tests.Infrastructure.SignInTestClient;
using Account = Tokama.Shared.Data.Entities.Account;

namespace Tokama.Tests.Features.Auth;

/// <summary>The account page through its form. A test that changes the password or counts tries has a database of its own.</summary>
public sealed class AccountPageTests(TestDb db, DatabaseFixture databases) : IClassFixture<TestDb>
{
    private const string _new = "another long password 7K";
    private const string _wrong = "not the password at all";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<TestDb> NewDbAsync()
    {
        var own = new TestDb(databases);
        await own.InitializeAsync();
        return own;
    }

    private static TokamaWebFactory Start(
        TestDb own, IPasswordHasher<Account>? hasher = null, IReadOnlyDictionary<string, string?>? settings = null, DbFault? fault = null) =>
        new(own.ConnectionString, settings, TestSignIn.Cookie, Now, testServices: services =>
        {
            if (hasher is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(hasher));
            }

            if (fault is not null)
            {
                services.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(fault));
            }
        });

    /// <summary>A browser that signed in with the password, so it is a known one.</summary>
    private static async Task<HttpClient> SignedInAsync(TokamaWebFactory factory)
    {
        var browser = factory.CreateSignInClient();
        using var done = await SubmitAsync(browser, "/signin", ("password", TestAccount.Password));
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        return browser;
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, string current = TestAccount.Password, string next = _new) =>
        SubmitAsync(client, "/settings/account", ("current", current), ("new", next));

    private static async Task<string> TextAsync(HttpResponseMessage response)
    {
        using (response)
        {
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        }
    }

    private static async Task<HttpStatusCode> OpenAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/settings/account", Ct);
        return response.StatusCode;
    }

    private static async Task<(string? Hash, string? Stamp)> StoredAsync(TestDb own)
    {
        await using var context = own.NewContext();
        var account = await context.Accounts.AsNoTracking().SingleAsync(Ct);
        return (account.PasswordHash, account.SessionStamp);
    }

    [Fact]
    public async Task Signed_out_the_account_page_sends_the_visitor_to_signin_with_the_way_back()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie);
        using var client = factory.CreateSignInClient();

        using var response = await client.GetAsync("/settings/account", Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/signin?returnUrl=%2Fsettings%2Faccount", Location(response));
    }

    private static string Anchor(string html, string href) =>
        System.Text.RegularExpressions.Regex.Matches(html, "<a [^>]*>", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))
            .Select(m => m.Value).First(a => a.Contains($"href=\"{href}\"", StringComparison.Ordinal) && a.Contains("subnav__link", StringComparison.Ordinal));

    [Fact]
    public async Task The_account_page_has_the_sign_out_controls_and_its_place_in_the_menu()
    {
        await using var app = await StartAsync(db);
        using var browser = TestHosts.Browser(app);
        await SignInAsAsync(browser);

        using var response = await browser.GetAsync("/settings/account", Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var action in new[] { "/signout", "/settings/account/signout-all" })
        {
            var form = html[html.IndexOf($"action=\"{action}\"", StringComparison.Ordinal)..];
            Assert.Contains("__RequestVerificationToken", form[..form.IndexOf("</form>", StringComparison.Ordinal)], StringComparison.Ordinal);
        }

        Assert.Matches("<nav class=\"subnav\" aria-label=\"Settings\">.*?<a [^>]*href=\"/settings/account\"[^>]*>", html.ReplaceLineEndings(" "));
        Assert.Contains("aria-current=\"page\"", Anchor(html, "/settings/account"), StringComparison.Ordinal);
        var header = html[html.IndexOf("<header", StringComparison.Ordinal)..html.IndexOf("</header>", StringComparison.Ordinal)];
        var nav = html[html.IndexOf("<nav class=\"nav\"", StringComparison.Ordinal)..];
        nav = nav[..nav.IndexOf("</nav>", StringComparison.Ordinal)];
        foreach (var part in new[] { header, nav })
        {
            Assert.DoesNotContain("href=\"/settings/account\"", part, StringComparison.Ordinal);
            Assert.DoesNotContain("/signout", part, StringComparison.Ordinal);
        }
        Assert.Matches("<nav class=\"nav\"[^>]*>.*?<a [^>]*href=\"/probe\"[^>]*>.*?<span>Settings</span></a>", html.ReplaceLineEndings(" "));
    }

    [Fact]
    public async Task A_new_password_keeps_this_browser_signed_in_and_ends_every_other_session_and_the_extension()
    {
        var own = await NewDbAsync();
        await using var _ = own;
        await using var h = SaveHarness.Create(own);
        using var extension = h.Client(await h.CreateTokenAsync());
        using var browser = await SignedInAsync(h.Factory);
        using var other = await SignedInAsync(h.Factory);
        using var saved = await SaveHarness.PostAsync(extension, SaveHarness.Page("https://example.org/before"));
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);

        using var changed = await ChangeAsync(browser);

        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Equal("/settings/account", Location(changed));
        var page = await TextAsync(await browser.GetAsync("/settings/account", Ct));
        Assert.Contains("Password changed. Your other browsers are signed out, and the extension must be connected again.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Password changed.", await TextAsync(await browser.GetAsync("/settings/account", Ct)), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, await OpenAsync(other));
        using var after = await SaveHarness.PostAsync(extension, SaveHarness.Page("https://example.org/after"));
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Empty(await h.TokensAsync(tokens => tokens.ListAsync(Ct)));

        using var visitor = h.Factory.CreateSignInClient();
        using var old = await SubmitAsync(visitor, "/signin", ("password", TestAccount.Password));
        Assert.Contains("That isn’t the password.", await TextAsync(old), StringComparison.Ordinal);
        using var fresh = await SubmitAsync(visitor, "/signin", ("password", _new));
        Assert.Equal(HttpStatusCode.Redirect, fresh.StatusCode);
    }

    [Fact]
    public async Task After_a_change_this_browser_still_has_tries_of_its_own()
    {
        var own = await NewDbAsync();
        await using var __ = own;
        await using var factory = Start(own);
        using var browser = await SignedInAsync(factory);
        using var changed = await ChangeAsync(browser);
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);

        using var stranger = factory.CreateSignInClient();
        for (var i = 0; i < SignInTries.PerAddress; i++)
        {
            using var wrong = await SubmitAsync(stranger, "/signin", ("password", _wrong));
        }

        using var mine = await ChangeAsync(browser, _wrong);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
    }

    [Fact]
    public async Task A_wrong_current_password_or_a_short_new_one_changes_nothing()
    {
        var own = await NewDbAsync();
        await using var _ = own;
        await using var h = SaveHarness.Create(own);
        using var extension = h.Client(await h.CreateTokenAsync());
        using var browser = await SignedInAsync(h.Factory);
        var before = await StoredAsync(own);

        var refused = await TextAsync(await ChangeAsync(browser, _wrong));
        var tooShort = await TextAsync(await ChangeAsync(browser, next: "eleven char"));

        Assert.Contains("That isn’t your current password.", refused, StringComparison.Ordinal);
        Assert.Contains("That’s too short. Use 12 characters or more.", tooShort, StringComparison.Ordinal);
        foreach (var page in new[] { refused, tooShort })
        {
            Assert.DoesNotContain(_wrong, page, StringComparison.Ordinal);
            Assert.DoesNotContain(TestAccount.Password, page, StringComparison.Ordinal);
            Assert.DoesNotContain(_new, page, StringComparison.Ordinal);
        }

        Assert.Equal(before, await StoredAsync(own));
        using var saved = await SaveHarness.PostAsync(extension, SaveHarness.Page("https://example.org/still"));
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
    }

    [Fact]
    public async Task A_session_without_the_password_cannot_guess_it_without_limit()
    {
        var own = await NewDbAsync();
        await using var _ = own;
        await using var factory = Start(own);
        using var stolen = factory.CreateSignInClient();
        await SignInAsAsync(stolen);
        var before = await StoredAsync(own);

        // A short new password guesses nothing, so it costs no try.
        for (var i = 0; i <= SignInTries.PerAddress; i++)
        {
            using var free = await ChangeAsync(stolen, _wrong, "short");
            Assert.Equal(HttpStatusCode.OK, free.StatusCode);
        }

        for (var i = 0; i < SignInTries.PerAddress; i++)
        {
            using var wrong = await ChangeAsync(stolen, _wrong);
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        }

        using var right = await ChangeAsync(stolen);
        Assert.Equal(HttpStatusCode.TooManyRequests, right.StatusCode);
        Assert.Equal("900", right.Headers.GetValues("Retry-After").Single());
        Assert.Contains("Too many wrong tries. Try again in 15 minutes.", await TextAsync(right), StringComparison.Ordinal);
        Assert.Equal(before, await StoredAsync(own));

        // The time that is really left, not the window.
        factory.Clock.Advance(SignInTries.Window - TimeSpan.FromSeconds(30));
        using var late = await ChangeAsync(stolen);
        Assert.Contains("Try again in 1 minute.", await TextAsync(late), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_password_that_was_reset_while_it_was_checked_is_not_written_over()
    {
        var own = await NewDbAsync();
        await using var __ = own;
        var reset = false;
        var hasher = new ResetAfterCheck(() =>
        {
            if (reset)
            {
                using var context = own.NewContext();
                context.Accounts.ExecuteUpdate(
                    set => set.SetProperty(a => a.PasswordHash, (string?)null).SetProperty(a => a.SessionStamp, (string?)null));
            }
        });
        await using var factory = Start(own, hasher);
        using var browser = await SignedInAsync(factory);
        reset = true;
        using var changed = await ChangeAsync(browser);

        Assert.Contains("That isn’t your current password.", await TextAsync(changed), StringComparison.Ordinal);
        Assert.Equal((null, null), await StoredAsync(own));
    }

    [Fact]
    public async Task The_password_and_the_session_stamp_are_written_together_and_no_password_reaches_a_log_line()
    {
        var own = await NewDbAsync();
        await using var __ = own;
        var failing = false;
        var refuse = new DbFault("account", () => DbFaults.Refused()) { Setting = "session_stamp", Stays = true, Only = _ => failing };
        await using var factory = Start(own, settings: TestLogs.Everything, fault: refuse);
        using var browser = await SignedInAsync(factory);
        var before = await StoredAsync(own);
        var seen = new List<string> { await TextAsync(await ChangeAsync(browser, _wrong)) };

        failing = true;
        using (var failed = await ChangeAsync(browser))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            seen.Add(await TextAsync(failed));
        }

        Assert.True(refuse.Happened);
        Assert.Equal(before, await StoredAsync(own));
        failing = false;

        // In the address they are no passwords: only the form is read.
        var html = await browser.GetStringAsync("/settings/account", Ct);
        using var inAddress = await PostFormAsync(browser, $"/settings/account?current={Uri.EscapeDataString(TestAccount.Password)}&new={Uri.EscapeDataString(_new)}", html);
        Assert.Equal(HttpStatusCode.OK, inAddress.StatusCode);
        Assert.Equal(before, await StoredAsync(own));

        using var changed = await ChangeAsync(browser);
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        var after = await StoredAsync(own);

        Assert.Contains(LogLevel.Trace, factory.Logs.Levels);
        Assert.Contains(factory.Logs.Lines, line => line.Contains("wrong current password was refused", StringComparison.Ordinal));
        var lines = factory.Logs.Lines.Concat(seen).ToList();
        // As typed, and as it would stand in an address.
        foreach (var needle in new[] { TestAccount.Password, _new, _wrong, before.Hash!, after.Hash!, before.Stamp!, after.Stamp! }.SelectMany(n => new[] { n, Uri.EscapeDataString(n) }))
        {
            Assert.DoesNotContain(lines, line => line.Contains(needle, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("http://nas.local", null, true)]
    [InlineData("http://192.0.2.20:8080", null, true)]
    [InlineData("http://localhost", null, false)]
    [InlineData("http://127.0.0.1", null, false)]
    [InlineData("https://nas.local", null, false)]
    [InlineData("http://nas.local", "https", false)]
    public async Task The_plain_http_line_shows_only_when_the_password_would_cross_a_network(string address, string? forwarded, bool shown)
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie);
        // Cookies by hand: behind a proxy they are Secure, and this client would not send them back over http.
        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri(address) });
        if (forwarded is not null)
        {
            browser.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwarded);
        }

        using var signedIn = await browser.GetAsync($"{TestCookieSignIn.Path}", Ct);
        browser.DefaultRequestHeaders.Add("Cookie", string.Join("; ", signedIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        var page = await TextAsync(await browser.GetAsync("/settings/account", Ct));

        Assert.Contains("Change password", page, StringComparison.Ordinal);
        Assert.Equal(shown, page.Contains("You’re on plain http", StringComparison.Ordinal));
    }

    /// <summary>The real hasher, with a step of the test's after a check.</summary>
    private sealed class ResetAfterCheck(Action afterCheck) : IPasswordHasher<Account>
    {
        private readonly PasswordHasher<Account> _real = new(Options.Create(new PasswordHasherOptions { IterationCount = Password.Iterations }));

        public string HashPassword(Account user, string password) => _real.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(Account user, string hashedPassword, string providedPassword)
        {
            var result = _real.VerifyHashedPassword(user, hashedPassword, providedPassword);
            afterCheck();
            return result;
        }
    }
}
