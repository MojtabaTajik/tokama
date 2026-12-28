using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Auth.AuthTestKit;
using static Tokama.Tests.Infrastructure.SignInTestClient;

namespace Tokama.Tests.Features.Auth;

/// <summary><c>/setup</c> through the real forms. Whether there is a password is one row, so every test has its own database.</summary>
public sealed class SetupTests(PostgresFixture postgres)
{
    private const string _password = "correct horse battery";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<TestDb> NewInstallationAsync()
    {
        var db = new TestDb(postgres);
        await db.InitializeAsync();
        await using var context = db.NewContext();
        await TestAccount.ClearAsync(context);
        return db;
    }

    private static TokamaWebFactory Start(TestDb db, IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null) =>
        new(db.ConnectionString, settings, TestSignIn.Cookie, Now, services);

    private static Task<HttpResponseMessage> SetUpAsync(HttpClient client, string password = _password, string time = "08:30", string zone = "Europe/Berlin") =>
        SubmitAsync(client, "/setup", ("password", password), ("time", time), ("timeZone", zone));

    private static bool SetsSession(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith("__Host-tokama=", StringComparison.Ordinal));

    private static async Task<string> TextAsync(HttpResponseMessage response) =>
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));

    [Fact]
    public async Task It_makes_the_one_user_profile_and_schedule_signs_in_and_leads_to_the_feeds()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var browser = app.CreateSignInClient();
        var first = await browser.GetStringAsync("/setup", Ct);
        Assert.Contains("Two questions", first, StringComparison.Ordinal);
        Assert.Contains("features/auth/setup.js", first, StringComparison.Ordinal);

        using var done = await SetUpAsync(browser);

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal("/feeds", Location(done));
        Assert.True(SetsSession(done));
        using var feeds = await browser.GetAsync("/feeds", Ct);
        Assert.Equal(HttpStatusCode.OK, feeds.StatusCode);

        await using var context = db.NewContext();
        var user = await context.Users.SingleAsync(Ct);
        Assert.Null(user.Email);
        Assert.Equal(UserStatus.Active, user.Status);
        var profile = await context.Profiles.SingleAsync(Ct);
        Assert.Equal(user.Id, profile.UserId);
        var schedule = await context.Schedules.SingleAsync(Ct);
        Assert.Equal("Europe/Berlin", schedule.TimeZone);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], schedule.Days);
        Assert.Equal([new TimeOnly(8, 30)], schedule.Times);
        Assert.True(schedule.NextDueAt > app.Clock.GetUtcNow());
    }

    [Fact]
    public async Task With_a_password_set_it_is_gone_and_a_post_changes_nothing()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var first = app.CreateSignInClient();
        using var done = await SetUpAsync(first);
        await using var context = db.NewContext();
        var hash = await context.Accounts.Select(a => a.PasswordHash).SingleAsync(Ct);
        using var stranger = app.CreateSignInClient();

        using var page = await stranger.GetAsync("/setup", Ct);
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        var token = await stranger.GetStringAsync("/signin", Ct);
        using var again = await PostFormAsync(stranger, "/setup", token, ("password", "another password!"), ("time", "09:00"), ("timeZone", "UTC"));

        Assert.Equal("/signin", Location(again));
        Assert.False(SetsSession(again));
        Assert.Equal(hash, await context.Accounts.AsNoTracking().Select(a => a.PasswordHash).SingleAsync(Ct));
        Assert.Equal(1, await context.Users.CountAsync(Ct));
    }

    [Fact]
    public async Task Of_two_setups_at_once_one_wins_and_the_other_is_not_signed_in()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var one = app.CreateSignInClient();
        using var two = app.CreateSignInClient();
        var onePage = await one.GetStringAsync("/setup", Ct);
        var twoPage = await two.GetStringAsync("/setup", Ct);
        Task<HttpResponseMessage> Post(HttpClient client, string page, string password) =>
            PostFormAsync(client, "/setup", page, ("password", password), ("time", "07:00"), ("timeZone", "UTC"));

        await using var holder = new NpgsqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        Task<HttpResponseMessage>[] posts;
        await using (var held = await holder.BeginTransactionAsync(Ct))
        {
            await using (var command = new NpgsqlCommand("SELECT 1 FROM account FOR UPDATE", holder, held))
            {
                await command.ExecuteScalarAsync(Ct);
            }

            posts = [Post(one, onePage, "the first password"), Post(two, twoPage, "the second password")];
            await using var context = db.NewContext();
            var started = TimeProvider.System.GetTimestamp();
            while (await context.Database
                       .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                       .SingleAsync(Ct) < 2)
            {
                Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(30), "The two posts never waited.");
                await Task.Delay(20, Ct);
            }

            await held.RollbackAsync(Ct);
        }

        var answers = await Task.WhenAll(posts);

        var winner = answers[0].Headers.Location!.OriginalString == "/feeds" ? 0 : 1;
        Assert.Equal("/signin", Location(answers[1 - winner]));
        Assert.True(SetsSession(answers[winner]));
        Assert.False(SetsSession(answers[1 - winner]));
        await using var after = db.NewContext();
        Assert.Equal(1, await after.Users.CountAsync(Ct));
        Assert.Equal(1, await after.Schedules.CountAsync(Ct));
        using var browser = app.CreateSignInClient();
        using var wrong = await SubmitAsync(browser, "/signin", ("password", winner == 0 ? "the second password" : "the first password"));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        using var right = await SubmitAsync(browser, "/signin", ("password", winner == 0 ? "the first password" : "the second password"));
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
    }

    [Fact]
    public async Task A_schedule_that_fails_leaves_no_password_and_no_user()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(
            db, TestLogs.Everything, s => s.AddScoped<IFirstSchedule, FailingSchedule>());
        using var browser = app.CreateSignInClient();

        using var failed = await SetUpAsync(browser);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.False(SetsSession(failed));
        Assert.DoesNotContain(_password, await TextAsync(failed), StringComparison.Ordinal);
        Assert.Contains(app.Logs.Lines, line => line.Contains("The schedule failed.", StringComparison.Ordinal));
        Assert.DoesNotContain(app.Logs.Lines, line => line.Contains(_password, StringComparison.Ordinal));
        await using var context = db.NewContext();
        Assert.Null(await context.Accounts.Select(a => a.PasswordHash).SingleAsync(Ct));
        Assert.Equal(0, await context.Users.CountAsync(Ct));
        Assert.Equal(0, await context.Schedules.CountAsync(Ct));
    }

    [Fact]
    public async Task A_password_in_the_address_is_not_read()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var browser = app.CreateSignInClient();
        var form = await browser.GetStringAsync("/setup", Ct);

        using var refused = await PostFormAsync(browser, "/setup?password=" + Uri.EscapeDataString(_password), form, ("time", "08:30"), ("timeZone", "UTC"));

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        await using var context = db.NewContext();
        Assert.Null(await context.Accounts.Select(a => a.PasswordHash).SingleAsync(Ct));
    }

    [Fact]
    public async Task After_a_reset_it_asks_only_for_a_password_and_leaves_the_rest_as_it_was()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var first = app.CreateSignInClient();
        using var done = await SetUpAsync(first);
        await using var context = db.NewContext();
        var before = await context.Schedules.AsNoTracking().SingleAsync(Ct);
        var stamp = await context.Accounts.Select(a => a.SessionStamp).SingleAsync(Ct);
        await TestAccount.RemovePasswordAsync(context);
        using var browser = app.CreateSignInClient();
        var page = WebUtility.HtmlDecode(await browser.GetStringAsync("/setup", Ct));
        Assert.Contains("Choose a new", page, StringComparison.Ordinal);
        Assert.Contains("Save and open Tokama", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"timeZone\"", page, StringComparison.Ordinal);

        using var again = await SubmitAsync(browser, "/setup", ("password", "a brand new password"));

        Assert.Equal("/today", Location(again));
        var after = await context.Schedules.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((before.TimeZone, before.UpdatedAt), (after.TimeZone, after.UpdatedAt));
        Assert.Equal(before.Times, after.Times);
        Assert.Equal(1, await context.Users.CountAsync(Ct));
        var newStamp = await context.Accounts.AsNoTracking().Select(a => a.SessionStamp).SingleAsync(Ct);
        Assert.NotEqual(stamp, newStamp);
        // 32 random bytes as base64url.
        Assert.Equal(43, newStamp!.Length);

        // The session from before the reset is over.
        using var old = await first.GetAsync("/settings/account", Ct);
        Assert.Equal(HttpStatusCode.Redirect, old.StatusCode);
    }

    [Fact]
    public async Task Eleven_characters_are_refused_and_twelve_are_taken_with_their_spaces()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var browser = app.CreateSignInClient();

        using var tooShort = await SetUpAsync(browser, "eleven char", "08:30", "Europe/Berlin");

        Assert.Equal(HttpStatusCode.OK, tooShort.StatusCode);
        var html = await TextAsync(tooShort);
        Assert.Contains("That’s too short. Use 12 characters or more.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("eleven char", html, StringComparison.Ordinal);
        Assert.Contains("value=\"08:30\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"Europe/Berlin\" selected", html, StringComparison.Ordinal);
        Assert.DoesNotContain("features/auth/setup.js", html, StringComparison.Ordinal);

        using var taken = await SetUpAsync(browser, " ten chars. ");
        Assert.Equal(HttpStatusCode.Redirect, taken.StatusCode);
        using var other = app.CreateSignInClient();
        using var trimmed = await SubmitAsync(other, "/signin", ("password", "ten chars."));
        Assert.Equal(HttpStatusCode.OK, trimmed.StatusCode);
        using var exact = await SubmitAsync(other, "/signin", ("password", " ten chars. "));
        Assert.Equal(HttpStatusCode.Redirect, exact.StatusCode);
    }

    [Theory]
    [InlineData("", "Europe/Berlin", "Enter a time, such as 07:00.")]
    [InlineData("25:00", "Europe/Berlin", "Enter a time, such as 07:00.")]
    [InlineData("08:30:15", "Europe/Berlin", "Enter a time, such as 07:00.")]
    [InlineData("08:30", "Mars/Olympus", "Pick a time zone from the list.")]
    public async Task A_bad_time_or_zone_gets_its_message_and_sets_nothing(string time, string zone, string message)
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var browser = app.CreateSignInClient();

        using var refused = await SetUpAsync(browser, _password, time, zone);
        var id = message.StartsWith("Enter", StringComparison.Ordinal) ? "setup-time-error" : "setup-zone-error";
        Assert.Contains($"aria-describedby=\"{id}\"", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains(message, await TextAsync(refused), StringComparison.Ordinal);
        await using var context = db.NewContext();
        Assert.Null(await context.Accounts.Select(a => a.PasswordHash).SingleAsync(Ct));
    }

    [Fact]
    public async Task With_Schedules_off_it_asks_only_for_the_password()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db, new Dictionary<string, string?> { ["Schedules:Enabled"] = "false" });
        using var browser = app.CreateSignInClient();
        var page = WebUtility.HtmlDecode(await browser.GetStringAsync("/setup", Ct));
        Assert.Contains("One question, then it’s yours.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"timeZone\"", page, StringComparison.Ordinal);

        using var done = await SubmitAsync(browser, "/setup", ("password", _password));

        Assert.Equal("/feeds", Location(done));
        await using var context = db.NewContext();
        Assert.Equal(0, await context.Schedules.CountAsync(Ct));
    }

    [Fact]
    public async Task Without_a_password_every_page_leads_to_setup_and_nothing_else_opens()
    {
        await using var db = await NewInstallationAsync();
        await using var app = Start(db);
        using var client = app.CreateSignInClient();

        foreach (var start in new[] { "/", "/today", "/signin" })
        {
            var path = start;
            for (var hop = 0; hop < 3 && path != "/setup"; hop++)
            {
                using var response = await client.GetAsync(path, Ct);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                path = Location(response);
            }

            Assert.Equal("/setup", path);
        }

        using var api = await client.GetAsync("/api/interests/session", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        using var health = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private sealed class FailingSchedule : IFirstSchedule
    {
        public Task<bool> CreateAsync(string timeZone, TimeOnly time, CancellationToken ct) =>
            throw new InvalidOperationException("The schedule failed.");
    }
}
