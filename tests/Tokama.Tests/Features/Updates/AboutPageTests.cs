using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Versioning;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Updates;

/// <summary>What the person is told about updates: Settings, About, and the chip in the navigation.</summary>
public sealed partial class AboutPageTests(TestDb db) : IClassFixture<TestDb>, IAsyncLifetime
{
    private const string _page = "/settings/about";

    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await ChangeRowAsync(row =>
    {
        row.RunningVersion = row.PreviousVersion = row.LatestVersion = row.LatestNotes = null;
        row.AskedAt = row.AnsweredAt = row.FailedAt = row.LatestPublishedAt = null;
        row.CheckEnabled = true;
    });

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData("newer", "Tokama 1.5.0 is out", true)]
    [InlineData("newer, and today's check failed", "Tokama 1.5.0 is out", true)]
    [InlineData("off, with a newer one known", "Tokama doesn’t look for new versions.", false)]
    [InlineData("failed after an answer", "The last answer came yesterday at 12:00 UTC: 1.4.2 was the newest.", false)]
    [InlineData("never answered", "Couldn’t check for a new version. Tokama tries again tomorrow.", false)]
    [InlineData("up to date", "Checked yesterday at 12:00 UTC.", false)]
    [InlineData("running ahead of the newest", "You have the newest version", false)]
    [InlineData("never asked", "Tokama hasn’t looked for a new version yet. It looks once a day.", false)]
    public async Task The_card_and_the_chip_say_what_is_known(string state, string text, bool chip)
    {
        var yesterday = _now.AddDays(-1);
        await ChangeRowAsync(row =>
        {
            row.LatestVersion = state.StartsWith("newer", StringComparison.Ordinal) || state.StartsWith("off", StringComparison.Ordinal)
                ? "1.5.0"
                : state is "up to date" or "failed after an answer" ? "1.4.2"
                : state == "running ahead of the newest" ? "1.4.1"
                : null;
            row.AnsweredAt = row.LatestVersion is null ? null : yesterday;
            row.LatestPublishedAt = row.AnsweredAt;
            row.FailedAt = state is "newer, and today's check failed" or "failed after an answer" or "never answered" ? _now : null;
            row.CheckEnabled = !state.StartsWith("off", StringComparison.Ordinal);
        });
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var about = await GetAsync(client, _page);
        var today = await GetAsync(client, "/today");

        var card = Card().Match(about).Value;
        Assert.Contains(text, card, StringComparison.Ordinal);
        // A check that failed is drawn as a warning, with or without an earlier answer; nothing else is.
        Assert.Equal(state is "failed after an answer" or "never answered", card.Contains("notice--warn", StringComparison.Ordinal));
        foreach (var html in new[] { about, today })
        {
            Assert.Equal(chip, html.Contains("""<a aria-label="Update: 1.5.0" class="chip chip--ok nav__update" href="/settings/about"><span>Update<span class="nav__update-version">: 1.5.0</span></span></a>""", StringComparison.Ordinal));
            Assert.Equal(chip, html.Contains("nav__dot", StringComparison.Ordinal));
            Assert.Equal(chip, html.Contains(", an update is ready", StringComparison.Ordinal));
        }

        Assert.Equal(chip, about.Contains("""<span class="chip chip--ok subnav__count">1.5.0</span>""", StringComparison.Ordinal));
        Assert.Equal(state.StartsWith("newer", StringComparison.Ordinal), about.Contains("<h2>Update</h2>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_build_without_a_version_says_that_it_does_not_look()
    {
        await using var factory = App("0.0.0");
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.Contains("built from the source without a version number, so it doesn’t look for new versions.", card, StringComparison.Ordinal);
        Assert.DoesNotContain("It looks once a day.", card, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.9.0", "1.10.0", true)]
    [InlineData("1.10.0", "1.9.0", false)]
    [InlineData("1.10.0", "1.10.0", false)] // after the update the chip is gone, with no new answer
    public async Task The_chip_compares_versions_as_numbers(string runs, string latest, bool chip)
    {
        await ChangeRowAsync(row => (row.LatestVersion, row.AnsweredAt, row.LatestPublishedAt) = (latest, _now, _now));
        await using var factory = App(runs);
        using var client = await ClientAsync(factory);

        Assert.Equal(chip, (await GetAsync(client, "/today")).Contains("nav__update", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "23 December 2026", "today at 06:30 UTC")]
    [InlineData("Europe/Berlin", "24 December 2026", "today at 07:30")]
    public async Task Days_and_times_are_in_the_zone_of_the_schedule(string? zone, string released, string answered)
    {
        await ChangeRowAsync(row =>
        {
            row.LatestVersion = "1.5.0";
            row.LatestPublishedAt = new DateTimeOffset(2026, 12, 23, 23, 30, 0, TimeSpan.Zero);
            row.AnsweredAt = new DateTimeOffset(2026, 12, 21, 6, 30, 0, TimeSpan.Zero);
        });
        await using var factory = App();
        using var client = await ClientAsync(factory, zone);

        var newer = await GetAsync(client, _page);
        await ChangeRowAsync(row => row.LatestVersion = "1.4.2");
        var upToDate = await GetAsync(client, _page);

        Assert.Contains($"Released {released}", newer, StringComparison.Ordinal);
        Assert.Contains($"Checked {answered}.", upToDate, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_release_text_is_shown_as_text_and_the_only_link_to_the_release_is_ours()
    {
        const string notes = "<script>alert(1)</script>\n[more](https://evil.example/a)\n<a href=\"https://evil.example/b\">b</a> https://evil.example/c";
        await ChangeRowAsync(row => (row.LatestVersion, row.LatestNotes, row.LatestPublishedAt) = ("1.5.0", notes, _now));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        using var response = await client.GetAsync(new Uri(_page, UriKind.Relative), Ct);
        var raw = await response.Content.ReadAsStringAsync(Ct);

        var shown = Notes().Match(raw).Groups[1].Value;
        Assert.DoesNotContain("<", shown, StringComparison.Ordinal);
        Assert.Equal(notes, WebUtility.HtmlDecode(shown).ReplaceLineEndings("\n"));
        Assert.DoesNotContain("href=\"https://evil", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", raw, StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/MojtabaTajik/tokama/releases/tag/v1.5.0\"", raw, StringComparison.Ordinal);
    }

    [Theory]
    // An update happened, without and with a newer one out; then only a newer one out; then neither.
    [InlineData("1.3.0", "1.4.2", "1.3.0", "before-1.4.2-from-1.3.0")]
    [InlineData("1.3.0", "1.5.0", "1.3.0", "before-1.4.2-from-1.3.0")]
    [InlineData(null, "1.5.0", "1.4.2", "before-1.5.0-from-1.4.2")]
    [InlineData(null, null, "1.4.2", null)]
    public async Task The_way_back_names_the_copy_and_the_version_before(string? previous, string? latest, string example, string? copy)
    {
        await ChangeRowAsync(row => (row.PreviousVersion, row.LatestVersion) = (previous, latest));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var about = await GetAsync(client, _page);

        Assert.Contains($"for example <code>:{example}</code>", about, StringComparison.Ordinal);
        const string missing = "No such name in the list? Then that update didn’t change the database: put no copy back and go on with step 3.";
        var put = copy is null
            ? "After an update, run it again with the name of the copy made before that update at the end: it starts with <code>before-</code> and the new version."
            : $"Run it again with the name that starts with <code>{copy}</code> at the end.";
        Assert.Contains($"This lists your copies. {put} {missing}", about, StringComparison.Ordinal);
        Assert.Contains("Before an update changes the database, Tokama copies it.", about, StringComparison.Ordinal);
        Assert.Contains("value=\"docker compose stop\"", about, StringComparison.Ordinal);
        Assert.Contains("value=\"docker compose run --rm tokama restore\"", about, StringComparison.Ordinal);
        // Each Copy button names a field of its own.
        var buttons = CopyButton().Matches(about).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(5, buttons.Distinct().Count());
        Assert.All(buttons, id => Assert.Single(Regex.Matches(about, $" id=\"{id}\"")));
    }

    [Fact]
    public async Task The_switch_saves_and_takes_the_chip_away_at_once()
    {
        await ChangeRowAsync(row => row.LatestVersion = "1.5.0");
        await using var factory = App();
        using var client = await ClientAsync(factory);

        using var page = await client.GetAsync(new Uri(_page, UriKind.Relative), Ct);
        using var withoutToken = await client.PostAsync(new Uri(_page, UriKind.Relative), new FormUrlEncodedContent([]), Ct);
        using var notABool = await RenderedForm.SubmitAsync(client, page, "check", ("check", "maybe"));

        Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, notABool.StatusCode);
        Assert.True((await RowAsync()).CheckEnabled);

        using var off = await RenderedForm.SubmitAsync(client, page, "check");

        Assert.Equal(_page, off.Headers.Location?.OriginalString);
        Assert.False((await RowAsync()).CheckEnabled);
        var after = await GetAsync(client, _page);
        Assert.DoesNotContain("nav__update", after, StringComparison.Ordinal);
        Assert.DoesNotContain("checked", Box().Match(after).Value, StringComparison.Ordinal);

        using var on = await RenderedForm.SubmitAsync(client, page, "check", ("check", "true"));

        Assert.True((await RowAsync()).CheckEnabled);
        Assert.Contains("checked", Box().Match(await GetAsync(client, _page)).Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_visitor_who_is_not_signed_in_is_told_nothing()
    {
        await ChangeRowAsync(row => row.LatestVersion = "1.5.0");
        await using var factory = App();
        using var client = factory.CreateSignInClient();

        foreach (var path in new[] { "/signin", "/no-such-page", _page })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            var html = await response.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("1.5.0", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task With_the_feature_off_nothing_of_it_is_left()
    {
        await ChangeRowAsync(row => row.LatestVersion = "1.5.0");
        await using var factory = App(settings: new() { ["Updates:Enabled"] = "false" });
        using var client = await ClientAsync(factory);

        using var about = await client.GetAsync(new Uri(_page, UriKind.Relative), Ct);
        var schedule = await GetAsync(client, "/settings/schedule");

        Assert.Equal(HttpStatusCode.NotFound, about.StatusCode);
        Assert.DoesNotContain(_page, schedule, StringComparison.Ordinal);
        Assert.DoesNotContain("nav__update", schedule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_still_renders_when_the_table_cannot_be_read()
    {
        await using var factory = App();
        using var client = await ClientAsync(factory);
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlRawAsync("ALTER TABLE updates RENAME TO updates_gone", Ct);
        try
        {
            using var response = await client.GetAsync(new Uri("/today", UriKind.Relative), Ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains("nav__link--end", html, StringComparison.Ordinal);
            Assert.DoesNotContain("nav__update", html, StringComparison.Ordinal);
            Assert.Single(factory.Logs.Lines, l => l.Contains("Could not read whether a newer version is out", StringComparison.Ordinal));
        }
        finally
        {
            await context.Database.ExecuteSqlRawAsync("ALTER TABLE updates_gone RENAME TO updates", Ct);
        }
    }

    private TokamaWebFactory App(string version = "1.4.2", Dictionary<string, string?>? settings = null) =>
        new(db.ConnectionString, settings, testServices: services => services.AddSingleton(AppVersion.Parse(version)!));

    private async Task<HttpClient> ClientAsync(TokamaWebFactory factory, string? zone = null)
    {
        if (zone is not null)
        {
            await using var context = db.NewContext();
            context.Schedules.Add(new Schedule
            {
                TimeZone = zone,
                Days = [1],
                Times = [new TimeOnly(7, 0)],
                NextDueAt = _now.AddDays(7),
                UpdatedAt = _now,
            });
            await context.SaveChangesAsync(Ct);
        }

        var client = factory.CreateSignInClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, TestOwner.Id.ToString(CultureInfo.InvariantCulture));
        return client;
    }

    private static async Task<string> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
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

    [GeneratedRegex("<section class=\"card\">.*?</section>", RegexOptions.Singleline, 5000)]
    private static partial Regex Card();

    [GeneratedRegex("<p class=\"updates__notes\">(.*?)</p>", RegexOptions.Singleline, 5000)]
    private static partial Regex Notes();

    [GeneratedRegex("data-copy=\"([^\"]+)\"", RegexOptions.None, 5000)]
    private static partial Regex CopyButton();

    [GeneratedRegex("<input[^>]*name=\"check\"[^>]*>", RegexOptions.None, 5000)]
    private static partial Regex Box();
}
