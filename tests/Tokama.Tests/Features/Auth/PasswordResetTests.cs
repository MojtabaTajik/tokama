using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tokama.Features.Auth;
using Tokama.Features.Saves;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Hosting;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Auth.AuthTestKit;
using static Tokama.Tests.Infrastructure.SignInTestClient;

namespace Tokama.Tests.Features.Auth;

/// <summary><c>tokama reset-password</c> beside a running app, on one database, as in a container.</summary>
public sealed class PasswordResetTests(PostgresFixture postgres)
{
    private const string _old = "correct horse battery";
    private const string _new = "another long password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task It_signs_everything_out_opens_setup_without_a_restart_and_keeps_the_rest()
    {
        var db = new TestDb(postgres);
        await db.InitializeAsync();
        await using var database = db;
        await using (var fresh = db.NewContext())
        {
            await TestAccount.SetAsync(fresh, null);
        }

        await using var app = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie, clockStart: Now);
        using var browser = app.CreateSignInClient();
        using var done = await SubmitAsync(browser, "/setup", ("password", _old), ("time", "08:30"), ("timeZone", "Europe/Berlin"));
        Assert.Equal("/feeds", Location(done));
        await SeedAsync(db);
        using var extension = await ExtensionAsync(app, db);
        Assert.True((await SaveAsync(extension, "https://example.org/before")).IsSuccessStatusCode);
        using var signedIn = await browser.GetAsync("/feeds", Ct);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        var kept = await RowsAsync(db);
        var output = new StringWriter();

        var exitCode = Reset(db, output);

        Assert.Equal(0, exitCode);
        Assert.Equal(PasswordReset.Done, output.ToString().TrimEnd());
        Assert.Equal(kept, await RowsAsync(db));
        using var refused = await browser.GetAsync("/feeds", Ct);
        Assert.StartsWith("/signin", Location(refused), StringComparison.Ordinal);
        using var signIn = await browser.GetAsync("/signin", Ct);
        Assert.Equal("/setup", Location(signIn));
        using var disconnected = await SaveAsync(extension, "https://example.org/after");
        Assert.Equal(HttpStatusCode.Unauthorized, disconnected.StatusCode);

        using var again = await SubmitAsync(browser, "/setup", ("password", _new));
        Assert.Equal("/today", Location(again));
        using var other = app.CreateSignInClient();
        using var old = await SubmitAsync(other, "/signin", ("password", _old));
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);
        using var right = await SubmitAsync(other, "/signin", ("password", _new));
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
    }

    [Fact]
    public async Task Without_a_password_it_succeeds_and_says_the_same()
    {
        var db = new TestDb(postgres);
        await db.InitializeAsync();
        await using var database = db;
        await using (var fresh = db.NewContext())
        {
            await TestAccount.SetAsync(fresh, null);
        }

        var output = new StringWriter();

        Assert.Equal(0, Reset(db, output));
        Assert.Equal(PasswordReset.Done, output.ToString().TrimEnd());
    }

    // A second app on the same database, as the command is a second process.
    private static int Reset(TestDb db, TextWriter output) => TokamaHost.RunCommand(
        () => TestHosts.BuildWithAllWorkers(db.ConnectionString),
        services => services.GetRequiredService<PasswordReset>().RunAsync(),
        output);

    private static async Task SeedAsync(TestDb db)
    {
        await using var context = db.NewContext();
        var user = await context.Users.SingleAsync(Ct);
        var profile = await context.Profiles.SingleAsync(Ct);
        var feed = new Feed { Url = "https://example.org/feed", NextFetchAt = Now, FetchInterval = TimeSpan.FromHours(1), CreatedAt = Now };
        context.Add(feed);
        await context.SaveChangesAsync(Ct);
        context.Add(new Subscription { FeedId = feed.Id, CreatedAt = Now });
        context.Add(new Interest { Text = "Databases", SavedAt = Now });
        context.Add(new Digest
        {
            Status = DigestStatus.Ok,
            Trigger = DigestTrigger.Manual,
            WindowStart = Now.AddDays(-1),
            WindowEnd = Now,
            StartedAt = Now,
            FinishedAt = Now,
        });
        await context.SaveChangesAsync(Ct);
    }

    private static async Task<HttpClient> ExtensionAsync(TokamaWebFactory app, TestDb db)
    {
        await using var context = db.NewContext();
        var user = await context.Users.SingleAsync(Ct);
        await using var scope = app.Services.CreateAsyncScope();
        var (token, _) = await scope.ServiceProvider.GetRequiredService<ExtensionTokens>().CreateAsync(await context.Accounts.Select(a => a.SessionStamp).SingleAsync(Ct), Ct);
        var client = app.CreateSignInClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Assert.IsType<string>(token));
        // Connected, as after the extension's first call: a code that never connected would open nothing anyway soon.
        Assert.Equal(1, await context.ExtensionTokens.ExecuteUpdateAsync(set => set.SetProperty(t => t.ConnectedAt, Now), Ct));
        return client;
    }

    private static Task<HttpResponseMessage> SaveAsync(HttpClient extension, string url) =>
        extension.PostAsJsonAsync("/api/saves", new { url, title = "A title", kind = "page" }, Ct);

    // Every row of every table, but for the two that a reset is there to change and what a save writes.
    private static async Task<string> RowsAsync(TestDb db)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
                         "SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename NOT IN ('account', 'users') ORDER BY 1",
                         connection))
        await using (var reader = await list.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var rows = new System.Text.StringBuilder();
        foreach (var table in tables)
        {
#pragma warning disable CA2100 // The names come from the catalogue.
            await using var command = new NpgsqlCommand($"SELECT coalesce(string_agg(t::text, ';' ORDER BY t::text), '') FROM \"{table}\" t", connection);
#pragma warning restore CA2100
            rows.Append(table).Append(':').AppendLine((string)(await command.ExecuteScalarAsync(Ct))!);
        }

        return rows.ToString();
    }
}
