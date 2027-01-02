using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Tokama.Features.Updates;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.GitHub;
using Tokama.Shared.Versioning;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Updates;

/// <summary>
/// The check for a new version against a server on this machine: the app's own client, with every request sent there
/// instead of to GitHub.
/// </summary>
public sealed class UpdateCheckTests(TestDb db) : IClassFixture<TestDb>, IAsyncLifetime
{
    private const string _listPath = "/repos/MojtabaTajik/tokama/releases";

    private static readonly DateTimeOffset _start = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly List<Dictionary<string, string>> _headers = [];
    private readonly List<(HttpMethod Method, Uri Uri)> _asked = [];
    private Func<HttpContext, Task> _respond = context => Json(context, List(Entry()));
    private LocalHttpServer _server = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _server = await LocalHttpServer.StartAsync(app => app.Run(context =>
        {
            lock (_headers)
            {
                _headers.Add(context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase));
            }

            return context.Request.Path == _listPath ? _respond(context) : Json(context, List(Entry("v9.9.9")));
        }));
        await ChangeRowAsync(row =>
        {
            row.RunningVersion = row.PreviousVersion = row.LatestVersion = null;
            row.AskedAt = row.AnsweredAt = row.FailedAt = null;
            row.MoreReleases = false;
            row.CheckEnabled = true;
        });
        await db.EmptyAsync("releases");
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task The_request_goes_to_the_one_address_and_says_nothing_about_this_copy()
    {
        _respond = context =>
        {
            context.Response.Headers.SetCookie = "seen=1; Path=/";
            context.Response.Headers.Link = "<https://api.github.com/repositories/1/releases?per_page=20&page=2>; rel=\"next\"";
            return Json(context, List(Entry()));
        };
        await using var factory = App();
        using var activity = new Activity("a-request-of-the-app").Start();

        await RunAsync(factory);
        factory.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync(factory);

        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, asked => Assert.Equal(
            (HttpMethod.Get, "https://api.github.com/repos/MojtabaTajik/tokama/releases?per_page=20"),
            (asked.Method, asked.Uri.AbsoluteUri)));
        // Exactly these, the second time too: no cookie, no trace header, no version and no id.
        Assert.All(_headers, headers =>
        {
            Assert.Equal(
                ["Accept", "Host", "User-Agent", "X-GitHub-Api-Version"],
                headers.Keys.Order(StringComparer.OrdinalIgnoreCase));
            Assert.Equal("tokama", headers["User-Agent"]);
            Assert.Equal("application/vnd.github+json", headers["Accept"]);
            Assert.Equal("2022-11-28", headers["X-GitHub-Api-Version"]);
        });
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(GitHubReleases.HttpClientName);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
    }

    [Fact]
    public async Task A_good_answer_is_stored_and_clears_the_last_failure()
    {
        await ChangeRowAsync(row => row.FailedAt = _start.AddDays(-1));
        _respond = context => Json(context, List(Entry(published: "2026-12-20T10:30:00+02:00", notes: "Faster.")));
        await using var factory = App();

        await RunAsync(factory);

        var row = await RowAsync();
        Assert.Equal("1.5.0", row.LatestVersion);
        Assert.False(row.MoreReleases);
        var release = Assert.Single(await ReleasesAsync());
        Assert.Equal(("1.5.0", new DateTimeOffset(2026, 12, 20, 8, 30, 0, TimeSpan.Zero), "Faster."), (release.Version, release.PublishedAt, release.Notes));
        Assert.Equal(_start, row.AnsweredAt);
        Assert.Null(row.FailedAt);
    }

    public static TheoryData<string?, string> Notes() => new()
    {
        { null, "" },
        { "one\r\ntwo\nthree\rfour\tfive", "one\ntwo\nthreefour five" },
        { "a\0b\u0007c\u001bd\u007fe\u009ff", "abcdef" },
        { "\u061Ca\u200Eb\u200Fc\u202Ad\u202Ee\u2066f\u2069g", "abcdefg" },
        { "<script>x</script> [a](https://example.com)", "<script>x</script> [a](https://example.com)" },
        { new string('a', 4001), new string('a', 4000) },
        { new string('a', 3998) + "\U0001F389z", new string('a', 3998) + "\U0001F389" },
        { new string('a', 3999) + "\U0001F389z", new string('a', 3999) },
    };

    [Theory]
    [MemberData(nameof(Notes), DisableDiscoveryEnumeration = true)]
    public async Task The_notes_are_stored_as_short_plain_text(string? sent, string stored)
    {
        _respond = context => Json(context, List(Entry(notes: sent)));
        await using var factory = App();

        await RunAsync(factory);

        Assert.Equal(stored, Assert.Single(await ReleasesAsync()).Notes);
    }

    [Fact]
    public async Task One_bad_entry_does_not_lose_the_others_and_the_highest_version_is_the_newest()
    {
        var good = Entry("v1.4.3", notes: "x");
        _respond = context => Json(context, List(
            Entry("v1.0.9", notes: "nine"),
            Entry("v9.0.0").Replace("\"draft\":false", "\"draft\":true", StringComparison.Ordinal),
            Entry("v9.0.1").Replace("\"prerelease\":false", "\"prerelease\":true", StringComparison.Ordinal),
            "5",
            "null",
            "{}",
            "[]",
            Entry("v9.1"),
            Entry("v9.0.2", published: null),
            Entry("v9.0.3", notes: "half").Replace("half", "\\ud800", StringComparison.Ordinal),
            good.Replace("\"x\"", "5", StringComparison.Ordinal),
            Entry("v1.0.10", notes: "ten"),
            Entry("v1.0.10", notes: "ten again")));
        await using var factory = App();

        await RunAsync(factory);

        Assert.Equal("1.0.10", (await RowAsync()).LatestVersion);
        Assert.Equal([("1.0.10", "ten"), ("1.0.9", "nine")], (await ReleasesAsync()).Select(r => (r.Version, r.Notes)).Order());
    }

    [Fact]
    public async Task A_list_that_cannot_be_stored_leaves_the_one_before()
    {
        await using var factory = App();
        _respond = context => Json(context, List(Entry("v1.4.9", notes: "old")));
        await RunAsync(factory);
        await using (var context = db.NewContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER refuse BEFORE INSERT ON releases BEGIN SELECT RAISE(ABORT, 'refused'); END", Ct);
        }

        _respond = context => Json(context, List(Entry("v1.5.0")));
        factory.Clock.Advance(TimeSpan.FromDays(1));
        await Assert.ThrowsAsync<DbUpdateException>(() => RunAsync(factory));

        var row = await RowAsync();
        Assert.Equal(("1.4.9", _start), (row.LatestVersion, row.AnsweredAt));
        Assert.Equal(("1.4.9", "old"), Assert.Single((await ReleasesAsync()).Select(r => (r.Version, r.Notes))));
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00+14:00", false)]
    [InlineData("0001-01-01T00:00:00Z", false)]
    [InlineData("2019-12-31T23:59:59Z", false)]
    [InlineData("2020-01-01T00:00:00Z", true)]
    [InlineData("2100-12-31T23:59:59Z", true)]
    [InlineData("2101-01-01T00:00:00Z", false)]
    [InlineData("9999-12-31T23:59:59-14:00", false)]
    [InlineData("9999-12-31T23:59:59Z", false)]
    public async Task A_release_of_a_date_that_cannot_be_right_is_left_out(string published, bool kept)
    {
        _respond = context => Json(context, List(Entry("v1.5.0"), Entry("v1.6.0", published: published)));
        await using var factory = App();

        await RunAsync(factory);

        Assert.Equal(kept ? "1.6.0" : "1.5.0", (await RowAsync()).LatestVersion);
        Assert.Equal(kept ? 2 : 1, (await ReleasesAsync()).Count);
    }

    [Theory]
    [InlineData(19, false)]
    [InlineData(20, true)]
    [InlineData(21, true)]
    public async Task A_full_list_is_read_up_to_20_and_no_further_page_is_asked_for(int count, bool more)
    {
        // As large as a real one: five files with their uploader, and a long text.
        var file = new { name = new string('n', 40), browser_download_url = new string('u', 150), uploader = new string('o', 1500) };
        _respond = context =>
        {
            context.Response.Headers.Link = "</repos/MojtabaTajik/tokama/releases?per_page=20&page=2>; rel=\"next\"";
            return Json(context, List([.. Enumerable.Range(1, count).Select(i => JsonSerializer.Serialize(new
            {
                tag_name = $"v2.0.{i}",
                draft = false,
                prerelease = false,
                published_at = "2026-12-20T08:30:00Z",
                body = new string('b', 20_000),
                assets = Enumerable.Repeat(file, 5),
            }))]));
        };
        await using var factory = App();

        await RunAsync(factory);

        var row = await RowAsync();
        Assert.Equal((more, $"2.0.{Math.Min(count, 20)}"), (row.MoreReleases, row.LatestVersion));
        Assert.Equal(Math.Min(count, 20), (await ReleasesAsync()).Count);
        Assert.Equal(1, _server.Requests);
    }

    [Fact]
    public async Task Each_answer_replaces_the_releases_of_the_one_before()
    {
        await using var factory = App();
        _respond = context => Json(context, List(Entry("v1.4.3"), Entry("v1.5.0")));
        await RunAsync(factory);
        _respond = context => Json(context, List(Entry("v1.5.0", notes: "Changed."), Entry("v1.6.0")));
        factory.Clock.Advance(TimeSpan.FromDays(1));

        await RunAsync(factory);

        Assert.Equal([("1.5.0", "Changed."), ("1.6.0", "")], (await ReleasesAsync()).Select(r => (r.Version, r.Notes)).Order());
    }

    [Theory]
    [InlineData("tag v1.5")]
    [InlineData("tag 1.5.0")]
    [InlineData("tag v1.5.0-rc1")]
    [InlineData("tag v01.5.0")]
    [InlineData("draft")]
    [InlineData("prerelease")]
    [InlineData("no draft field")]
    [InlineData("no date")]
    [InlineData("a date that is none")]
    [InlineData("notes that are no text")]
    [InlineData("half a character")]
    [InlineData("not JSON")]
    [InlineData("an object, not a list")]
    [InlineData("an empty list")]
    [InlineData("201")]
    [InlineData("301")]
    [InlineData("302")]
    [InlineData("403")]
    [InlineData("404")]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("over 4 MB")]
    [InlineData("too slow")]
    [InlineData("cut off")]
    public async Task Any_other_answer_is_dropped_whole(string answer)
    {
        const string marker = "text-of-the-answer";
        var answeredAt = _start.AddDays(-2);
        await ChangeRowAsync(row =>
        {
            row.LatestVersion = "1.4.9";
            row.AnsweredAt = answeredAt;
        });
        await using (var context = db.NewContext())
        {
            context.Releases.Add(new Release { Version = "1.4.9", PublishedAt = answeredAt, Notes = "old" });
            await context.SaveChangesAsync(Ct);
        }
        var good = Entry(notes: marker);
        var list = List(good);
        _respond = context => answer switch
        {
            "tag v1.5" => Json(context, List(Entry("v1.5", notes: marker))),
            "tag 1.5.0" => Json(context, List(Entry("1.5.0", notes: marker))),
            "tag v1.5.0-rc1" => Json(context, List(Entry("v1.5.0-rc1", notes: marker))),
            "tag v01.5.0" => Json(context, List(Entry("v01.5.0", notes: marker))),
            "draft" => Json(context, list.Replace("\"draft\":false", "\"draft\":true", StringComparison.Ordinal)),
            "prerelease" => Json(context, list.Replace("\"prerelease\":false", "\"prerelease\":true", StringComparison.Ordinal)),
            "no draft field" => Json(context, list.Replace("\"draft\":false,", "", StringComparison.Ordinal)),
            "no date" => Json(context, List(Entry(published: null, notes: marker))),
            "a date that is none" => Json(context, List(Entry(published: marker, notes: marker))),
            "notes that are no text" => Json(context, list.Replace($"\"{marker}\"", "5", StringComparison.Ordinal)),
            "half a character" => Json(context, list.Replace(marker, marker + "\\ud800", StringComparison.Ordinal)),
            "not JSON" => Json(context, marker),
            "an object, not a list" => Json(context, good),
            "an empty list" => Json(context, "[]"),
            "over 4 MB" => Json(context, list + new string(' ', 4 * 1024 * 1024)),
            "too slow" => Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted),
            "cut off" => CutOff(context, list),
            "301" or "302" => Redirect(context, int.Parse(answer, CultureInfo.InvariantCulture), list),
            _ => Json(context, list, int.Parse(answer, CultureInfo.InvariantCulture)),
        };
        await using var factory = App(answer == "too slow" ? TimeSpan.FromMilliseconds(500) : null);

        await RunAsync(factory);

        var row = await RowAsync();
        Assert.Equal(("1.4.9", answeredAt), (row.LatestVersion, row.AnsweredAt));
        Assert.Equal("old", Assert.Single(await ReleasesAsync()).Notes);
        Assert.Equal(_start, row.FailedAt);
        // One request: a redirect is not followed.
        Assert.Equal(1, _server.Requests);
        var line = Assert.Single(factory.Logs.Lines, l => l.Contains("new version", StringComparison.Ordinal));
        Assert.DoesNotContain(marker, line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-23 * 60 - 59, false)]
    [InlineData(-24 * 60, true)]
    [InlineData(1, false)]
    [InlineData(60, true)] // the clock was wrong
    public async Task It_asks_at_most_once_a_day(int askedMinutesFromNow, bool asks)
    {
        await ChangeRowAsync(row => row.AskedAt = _start.AddMinutes(askedMinutesFromNow));
        await using var factory = App();

        await RunAsync(factory);

        Assert.Equal(asks ? 1 : 0, _server.Requests);
    }

    [Fact]
    public async Task Rounds_at_the_same_time_make_one_request()
    {
        await using var factory = App();
        _ = factory.Services;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RunAsync(factory), Ct)));

        Assert.Equal(1, _server.Requests);
    }

    [Fact]
    public async Task A_stop_during_the_request_counts_as_the_days_request()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _respond = async context =>
        {
            await stop.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted);
        };
        await using (var factory = App())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(factory, stop.Token));
        }

        await using var restarted = App();
        await RunAsync(restarted);

        Assert.Equal(1, _server.Requests);
        Assert.Null((await RowAsync()).FailedAt);
    }

    [Fact]
    public async Task Off_means_no_request_and_on_again_no_second_one()
    {
        await ChangeRowAsync(row => row.CheckEnabled = false);
        await using var factory = App();

        await RunAsync(factory);

        Assert.Equal(0, _server.Requests);
        // The version is remembered all the same.
        Assert.Equal("1.4.2", (await RowAsync()).RunningVersion);

        await ChangeRowAsync(row => row.CheckEnabled = true);
        await RunAsync(factory);
        await ChangeRowAsync(row => row.CheckEnabled = false);
        await RunAsync(factory);
        await ChangeRowAsync(row => row.CheckEnabled = true);
        await RunAsync(factory);

        Assert.Equal(1, _server.Requests);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public async Task An_answer_that_comes_after_switching_off_is_dropped(int status)
    {
        _respond = async context =>
        {
            await ChangeRowAsync(row => row.CheckEnabled = false);
            await Json(context, List(Entry()), status);
        };
        await using var factory = App();

        await RunAsync(factory);

        var row = await RowAsync();
        Assert.Equal((null, null, null), (row.LatestVersion, row.AnsweredAt, row.FailedAt));
        Assert.Empty(await ReleasesAsync());
    }

    [Fact]
    public async Task A_build_nobody_released_neither_asks_nor_is_remembered()
    {
        await ChangeRowAsync(row => row.RunningVersion = "1.4.2");
        await using var factory = App(version: "0.0.0");

        await RunAsync(factory);

        var row = await RowAsync();
        Assert.Equal(("1.4.2", null, null), (row.RunningVersion, row.PreviousVersion, row.AskedAt));
        Assert.Equal(0, _server.Requests);
    }

    [Fact]
    public async Task The_version_before_is_remembered_from_update_to_update()
    {
        (string Runs, string? Before)[] starts =
        [
            ("1.4.2", null), ("1.4.2", null), ("1.5.0", "1.4.2"), ("1.5.0", "1.4.2"), ("1.6.0", "1.5.0"), ("1.5.0", "1.6.0"),
        ];

        foreach (var (runs, before) in starts)
        {
            await using var factory = App(version: runs);
            await RunAsync(factory);

            var row = await RowAsync();
            Assert.Equal((runs, before), (row.RunningVersion, row.PreviousVersion));
        }
    }

    [Fact]
    public async Task An_update_asks_again_at_once_only_when_its_version_was_not_listed()
    {
        // The answer lists 1.5.0 and no other. The clock stands still: no request is due by the day.
        (string Runs, int Requests)[] starts = [("1.4.2", 1), ("1.5.0", 1), ("1.6.0", 2), ("1.6.0", 2)];

        foreach (var (runs, requests) in starts)
        {
            await using var factory = App(version: runs);
            await RunAsync(factory);

            Assert.Equal(requests, _server.Requests);
        }
    }

    [Theory]
    [InlineData("1.4.0", true, 1)]
    [InlineData("1.6.0", true, 0)] // the last answer already listed it
    [InlineData("1.4.0", false, 0)]
    public async Task An_update_with_a_migration_asks_at_once_as_any_other_does(string kept, bool checkOn, int requests)
    {
        var folder = Directory.CreateTempSubdirectory("tokama-update-");
        try
        {
            var live = Path.Combine(folder.FullName, "tokama.db");
            var connection = DatabaseFile.ConnectionString(live, pooling: false);
            DatabaseFile.NewFile(live).Dispose();
            await using (var before = new TokamaDbContext(TestDb.Options(connection)))
            {
                // All but the last migration, as the version before left it, an hour after its request.
                await before.GetService<IMigrator>().MigrateAsync(before.Database.GetMigrations().SkipLast(1).Last(), Ct);
                var row = await before.UpdateStates.SingleAsync(Ct);
                (row.RunningVersion, row.AskedAt, row.CheckEnabled) = ("1.5.0", _start.AddHours(-1), checkOn);
                before.Releases.Add(new Release { Version = kept, PublishedAt = _start.AddDays(-1), Notes = "" });
                await before.SaveChangesAsync(Ct);
            }

            var startup = new DatabaseFile(
                folder.FullName, c => new TokamaDbContext(TestDb.Options(c)), AppVersion.Parse("1.6.0")!, TimeProvider.System,
                NullLogger<DatabaseFile>.Instance);
            Assert.NotNull(await startup.PrepareAsync(Ct)); // a copy was made: the migration ran
            for (var start = 0; start < 2; start++)
            {
                await using var factory = App(version: "1.6.0", database: connection);
                await RunAsync(factory);

                Assert.Equal(requests, _server.Requests);
                Assert.Null(await startup.PrepareAsync(Ct)); // a restart
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_worker_checks_when_the_app_starts()
    {
        using var host = TestHosts.BuildDigest(db.ConnectionString, configure: builder =>
        {
            TestHosts.KeepWorkers(builder.Services, typeof(UpdateWorker));
            ToTheServer(builder.Services, "1.4.2", null);
        });

        await host.StartAsync(Ct);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        while ((await RowAsync()).AnsweredAt is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), patience.Token);
        }

        await host.StopAsync(Ct);
        Assert.Equal("1.5.0", (await RowAsync()).LatestVersion);
    }

    private static string Entry(string tag = "v1.5.0", string? published = "2026-12-20T08:30:00Z", string? notes = "") =>
        JsonSerializer.Serialize(new { tag_name = tag, draft = false, prerelease = false, published_at = published, body = notes });

    private static string List(params string[] releases) => $"[{string.Join(',', releases)}]";

    private async Task<List<Release>> ReleasesAsync()
    {
        await using var context = db.NewContext();
        return await context.Releases.ToListAsync(Ct);
    }

    private static Task Json(HttpContext context, string body, int status = 200)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(body, Encoding.UTF8, context.RequestAborted);
    }

    private static Task Redirect(HttpContext context, int status, string body)
    {
        context.Response.Headers.Location = "/elsewhere";
        return Json(context, body, status);
    }

    private static async Task CutOff(HttpContext context, string body)
    {
        context.Response.ContentLength = body.Length + 100;
        await context.Response.WriteAsync(body, context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        context.Abort();
    }

    private TokamaWebFactory App(TimeSpan? timeout = null, string version = "1.4.2", string? database = null) =>
        new(database ?? db.ConnectionString, testServices: services => ToTheServer(services, version, timeout));

    // Both together: a test build with a released version must never have the real address in reach.
    private void ToTheServer(IServiceCollection services, string version, TimeSpan? timeout)
    {
        services.AddSingleton(AppVersion.Parse(version)!);
        var client = services.AddHttpClient(GitHubReleases.HttpClientName)
            .AddHttpMessageHandler(() => new ToServer(_server, _asked));
        if (timeout is { } shorter)
        {
            client.ConfigureHttpClient(c => c.Timeout = shorter);
        }
    }

    private static async Task RunAsync(TokamaWebFactory factory, CancellationToken? ct = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UpdateCheck>().RunAsync(ct ?? Ct);
    }

    private async Task<UpdateState> RowAsync()
    {
        await using var context = db.NewContext();
        return await context.UpdateStates.SingleAsync(Ct);
    }

    private async Task ChangeRowAsync(Action<UpdateState> change)
    {
        await using var context = db.NewContext();
        change(await context.UpdateStates.SingleAsync(Ct));
        await context.SaveChangesAsync(Ct);
    }

    /// <summary>In front of the app's own handler: notes where the request wanted to go and sends it here.</summary>
    private sealed class ToServer(LocalHttpServer server, List<(HttpMethod, Uri)> asked) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (asked)
            {
                asked.Add((request.Method, request.RequestUri!));
            }

            request.RequestUri = server.Url(request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
