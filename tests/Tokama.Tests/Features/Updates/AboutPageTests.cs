using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Updates;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Versioning;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Updates;

/// <summary>What the person is told about versions: Settings, About, and the version or update chip in the navigation.</summary>
public sealed partial class AboutPageTests(TestDb db) : IClassFixture<TestDb>, IAsyncLifetime
{
    private const string _page = "/settings/about";

    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ChangeRowAsync(row =>
        {
            row.RunningVersion = row.PreviousVersion = row.LatestVersion = null;
            row.AskedAt = row.AnsweredAt = row.FailedAt = null;
            row.MoreReleases = false;
            row.CheckEnabled = true;
        });
        await db.EmptyAsync("releases");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData("newer", "Tokama 1.5.0 is out", true)]
    [InlineData("newer, and today's check failed", "Tokama 1.5.0 is out", true)]
    [InlineData("off, with a newer one known", "Tokama doesn’t look for new versions.", false)]
    [InlineData("failed after an answer", "The last answer came yesterday at 12:00 UTC: 1.4.2 was the newest.", false)]
    [InlineData("never answered", "Couldn’t check for a new version. Tokama tries again tomorrow.", false)]
    [InlineData("up to date", "Checked yesterday at 12:00 UTC.", false)]
    [InlineData("running ahead of the newest", "You have the newest version", false)]
    [InlineData("never asked", "Tokama hasn’t looked for a new version yet. It looks once a day, and after an update.", false)]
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
            Assert.Equal(chip ? 1 : 0, Regex.Count(html, """<a class="nav__update" href="/settings/about">(?:(?!</a>).)*Update to 1\.5\.0</a>""", RegexOptions.Singleline));
            // Never both: without a newer version, the running one is there instead.
            Assert.Equal(chip ? 0 : 1, Regex.Count(html, """<a aria-label="Tokama 1.4.2, about" class="nav__version" href="/settings/about">1\.4\.2</a>"""));
        }

        Assert.Equal(chip, about.Contains("""<span class="chip chip--ok subnav__count">1.5.0</span>""", StringComparison.Ordinal));
        Assert.Equal(chip, about.Contains("subnav__count", StringComparison.Ordinal));
        Assert.Equal(state.StartsWith("newer", StringComparison.Ordinal), about.Contains("<h2>Update</h2>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_build_without_a_version_says_that_it_does_not_look()
    {
        await using var factory = App("0.0.0");
        using var client = await ClientAsync(factory);

        var html = await GetAsync(client, _page);
        var card = Card().Match(html).Value;

        // No number to show in the bar.
        Assert.DoesNotContain("nav__version", html, StringComparison.Ordinal);
        Assert.Contains("built from the source without a version number, so it doesn’t look for new versions.", card, StringComparison.Ordinal);
        Assert.DoesNotContain("It looks once a day, and after an update.", card, StringComparison.Ordinal);
        var top = Top().Match(html).Value;
        Assert.Contains("<p class=\"card__title\">Tokama</p>", top, StringComparison.Ordinal);
        Assert.DoesNotContain("What’s new", top, StringComparison.Ordinal);
    }

    [Theory]
    // Known: folded on the page. Unknown: a link to the release, also with the check off. A newer one out: neither.
    [InlineData("known", true, false)]
    [InlineData("the last check failed", true, false)]
    [InlineData("a release without a text", false, true)]
    [InlineData("never answered", false, true)]
    [InlineData("off", false, true)]
    [InlineData("a newer one out", false, false)]
    public async Task The_top_says_what_is_new_in_the_version_that_runs(string state, bool folded, bool linked)
    {
        if (state != "never answered")
        {
            var mine = ("1.4.2", state == "a release without a text" ? "" : "Mine.");
            await ReleasedAsync(state == "a newer one out" ? [mine, ("1.5.0", "Theirs.")] : [mine]);
        }

        await ChangeRowAsync(row =>
        {
            row.CheckEnabled = state != "off";
            row.AnsweredAt = state == "never answered" ? null : _now;
            row.FailedAt = state is "never answered" or "the last check failed" ? _now : null;
        });
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var top = Top().Match(await GetAsync(client, _page)).Value;

        Assert.Contains("<p class=\"card__title\">Tokama 1.4.2</p>", top, StringComparison.Ordinal);
        Assert.Equal(folded, top.Contains("<details class=\"disclosure\">", StringComparison.Ordinal));
        Assert.Equal(folded, top.Contains("Mine.", StringComparison.Ordinal));
        Assert.DoesNotContain("Theirs.", top, StringComparison.Ordinal);
        Assert.Equal(folded || linked, top.Contains("What’s new in 1.4.2", StringComparison.Ordinal));
        string[] links = [ReleaseNotes.SiteUrl, SourceRepo.Url, SourceRepo.IssuesUrl];
        Assert.Equal(
            linked ? [SourceRepo.ReleaseUrl(AppVersion.Parse("1.4.2")!), .. links] : links,
            Regex.Matches(top, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
    }

    [Theory]
    [InlineData("1.9.0", "1.10.0", true)]
    [InlineData("1.10.0", "1.9.0", false)]
    [InlineData("1.10.0", "1.10.0", false)] // after the update the chip is gone, with no new answer
    public async Task The_chip_compares_versions_as_numbers(string runs, string latest, bool chip)
    {
        await ChangeRowAsync(row => (row.LatestVersion, row.AnsweredAt) = (latest, _now));
        await using var factory = App(runs);
        using var client = await ClientAsync(factory);

        Assert.Equal(chip, (await GetAsync(client, "/today")).Contains("nav__update", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "23 December 2026", "today at 06:30 UTC")]
    [InlineData("Europe/Berlin", "24 December 2026", "today at 07:30")]
    public async Task Days_and_times_are_in_the_zone_of_the_schedule(string? zone, string released, string answered)
    {
        // Late in the evening in UTC: the day depends on the reader's zone.
        await ReleasedAsync(new DateTimeOffset(2026, 12, 23, 23, 30, 0, TimeSpan.Zero), ("1.5.0", ""));
        await ChangeRowAsync(row =>
        {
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
    public async Task The_release_text_cannot_bring_markup_or_a_foreign_link()
    {
        const string notes = "<script>alert(1)</script>\n[more](https://evil.example/a)\n<a href=\"https://evil.example/b\">b</a> https://evil.example/c";
        await ReleasedAsync(("1.4.3", notes), ("1.5.0", notes));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        using var response = await client.GetAsync(new Uri(_page, UriKind.Relative), Ct);
        var raw = await response.Content.ReadAsStringAsync(Ct);

        // The older one is just as untrusted.
        Assert.Equal(2, Notes().Count(raw));
        var shown = Notes().Matches(raw)[1].Groups[1].Value;
        Assert.Contains("more (https://evil.example/a)", WebUtility.HtmlDecode(shown), StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https://evil", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", raw, StringComparison.Ordinal);
        Assert.Contains("href=\"https://github.com/MojtabaTajik/tokama/releases/tag/v1.5.0\"", raw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(800, 1, false)]
    [InlineData(801, 1, true)]
    [InlineData(1, 15, false)]
    [InlineData(1, 16, true)]
    public async Task A_long_release_text_is_folded(int length, int lines, bool folded)
    {
        var notes = string.Join('\n', Enumerable.Repeat(new string('a', length), lines)) + "\n";
        // The line break at the end counts as a character, so the text of exactly 800 goes without it.
        await ReleasedAsync(("1.5.0", length > 1 ? notes.TrimEnd() : notes));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.Contains("<div class=\"updates__notes\"><p class=\"updates__notes-text\">a", card, StringComparison.Ordinal);
        Assert.Contains("What’s new, from the release on GitHub", card, StringComparison.Ordinal);
        Assert.Equal(folded, card.Contains("<details class=\"disclosure\">", StringComparison.Ordinal));
        Assert.DoesNotContain("<details class=\"disclosure\" open", card, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_newer_version_has_its_text_the_newest_open_and_first()
    {
        // In the wrong order, with the version that runs and an older one; 1.4.10 is newer than 1.4.9.
        await ReleasedAsync(("1.4.3", "three"), ("1.4.1", "older"), ("1.4.10", "ten"), ("1.4.2", "running"), ("1.4.9", ""));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.Contains("Tokama 1.4.10 is out", card, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(card, "What’s new, from the releases on GitHub"));
        // Each row says its date, so the card does not say the newest one a second time.
        Assert.DoesNotContain("Released", card, StringComparison.Ordinal);
        Assert.DoesNotContain("older version", card, StringComparison.Ordinal);
        Assert.Equal(["1.4.10", "1.4.9", "1.4.3"], Regex.Matches(card, "<span>Tokama ([0-9.]+)</span>").Select(m => m.Groups[1].Value));
        Assert.Contains("<span class=\"updates__release-date\">21 December 2026</span>", card, StringComparison.Ordinal);
        // The newest is open, the older one folded; the one without a text has nothing to open.
        Assert.Equal(["<details class=\"disclosure\" open=\"open\">", "<details class=\"disclosure\">"], Regex.Matches(card, "<details[^>]*>").Select(m => m.Value));
        Assert.Contains("<p class=\"updates__release-line\"><span>Tokama 1.4.9</span>", card, StringComparison.Ordinal);
        Assert.DoesNotContain("older", card, StringComparison.Ordinal);
        Assert.DoesNotContain("running", card, StringComparison.Ordinal);
        Assert.DoesNotContain("every release", card, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, null)]
    [InlineData(4, "1 older version")]
    [InlineData(20, "17 older versions")]
    public async Task From_the_fourth_on_the_versions_are_behind_one_fold(int count, string? fold)
    {
        await ReleasedAsync([.. Enumerable.Range(1, count).Select(i => ($"2.0.{i}", i == 1 ? "" : "text"))]);
        await ChangeRowAsync(row => row.MoreReleases = count == 20);
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        var all = Enumerable.Range(1, count).Reverse().Select(i => $"2.0.{i}").ToList();
        Assert.Equal(all, Regex.Matches(card, "<span>Tokama ([0-9.]+)</span>").Select(m => m.Groups[1].Value));
        Assert.Single(Regex.Matches(card, "<details class=\"disclosure\" open=\"open\">"));
        var older = Regex.Match(card, "<span>([0-9]+ older versions?)</span>");
        Assert.Equal(fold, older.Success ? older.Groups[1].Value : null);
        if (older.Success)
        {
            // Three rows before the fold, the rest inside it, the oldest without a text as it is outside.
            Assert.Equal(3, Regex.Count(card[..older.Index], "<span>Tokama "));
            Assert.Contains("<p class=\"updates__release-line\"><span>Tokama 2.0.1</span>", card[older.Index..], StringComparison.Ordinal);
        }

        Assert.Equal(count == 20, card.Contains(
            "Only the newest versions are listed here. <a href=\"https://github.com/MojtabaTajik/tokama/releases\"",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_long_newest_text_stays_folded_among_several()
    {
        await ReleasedAsync(("1.4.3", "short"), ("1.5.0", new string('a', 801)));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.DoesNotContain(" open=", card, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_newer_version_is_shown_as_before_whatever_older_ones_are_kept()
    {
        await ReleasedAsync(("1.4.2", "running"), ("1.5.0", "Short."));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.Contains("Released 21 December 2026", card, StringComparison.Ordinal);
        Assert.Contains("<p class=\"steps__title\">What’s new, from the release on GitHub</p>", card, StringComparison.Ordinal);
        Assert.DoesNotContain("<details", card, StringComparison.Ordinal);
        Assert.DoesNotContain("<span>Tokama", card, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)] // the one that runs is in the list, so nothing is missing
    [InlineData(false, false, false)]
    public async Task Releases_that_did_not_fit_in_the_answer_are_pointed_to(bool full, bool withRunning, bool said)
    {
        await ReleasedAsync(withRunning ? [("1.4.2", ""), ("1.4.3", ""), ("1.5.0", "")] : [("1.4.3", ""), ("1.5.0", "")]);
        await ChangeRowAsync(row => row.MoreReleases = full);
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.Equal(said, card.Contains(
            "<a href=\"https://github.com/MojtabaTajik/tokama/releases\" rel=\"noopener noreferrer\">See every release on GitHub</a>",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_newer_version_known_from_before_the_releases_were_kept_has_no_date()
    {
        await ChangeRowAsync(row => (row.LatestVersion, row.AnsweredAt) = ("1.5.0", _now));
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var card = Card().Match(await GetAsync(client, _page)).Value;

        Assert.Contains("Tokama 1.5.0 is out", card, StringComparison.Ordinal);
        Assert.DoesNotContain("Released", card, StringComparison.Ordinal);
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
        Assert.Equal(4, buttons.Distinct().Count());
        Assert.All(buttons, id => Assert.Single(Regex.Matches(about, $" id=\"{id}\"")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1.5.0")]
    public async Task The_update_is_one_command_shown_once(string? latest)
    {
        await ChangeRowAsync(row => row.LatestVersion = latest);
        await using var factory = App();
        using var client = await ClientAsync(factory);

        var about = await GetAsync(client, _page);

        Assert.Single(Regex.Matches(about, "<span class=\"updates__half\">docker compose pull &&</span> <span class=\"updates__half\">docker compose up -d</span></code>"));
        Assert.Single(Regex.Matches(about, "docker compose pull"));
        // Only with a newer version out: a number in the image line would keep it away.
        Assert.Equal(latest is not null, about.Contains(
            "Is there a version number in the image line of <code>compose.yaml</code>? Change it back to <code>latest</code> first.",
            StringComparison.Ordinal));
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
            Assert.DoesNotContain("1.4.2", html, StringComparison.Ordinal);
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
            Assert.Contains("class=\"nav__link\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("nav__update", html, StringComparison.Ordinal);
            // The running version needs no table.
            Assert.Contains("nav__version", html, StringComparison.Ordinal);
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
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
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

    /// <summary>The releases as a check keeps them, and the highest of them as the newest.</summary>
    private Task ReleasedAsync(params (string Version, string Notes)[] releases) =>
        ReleasedAsync(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), releases);

    private async Task ReleasedAsync(DateTimeOffset published, params (string Version, string Notes)[] releases)
    {
        await using (var context = db.NewContext())
        {
            context.Releases.AddRange(releases.Select(r => new Release { Version = r.Version, PublishedAt = published, Notes = r.Notes }));
            await context.SaveChangesAsync(Ct);
        }

        var newest = releases.Select(r => AppVersion.Parse(r.Version)!).Max(AppVersion.Order)!.ToString();
        await ChangeRowAsync(row => row.LatestVersion = newest);
    }

    private async Task ChangeRowAsync(Action<UpdateState> change)
    {
        await using var context = db.NewContext();
        change(await context.UpdateStates.SingleAsync(Ct));
        await context.SaveChangesAsync(Ct);
    }

    [GeneratedRegex("<section class=\"page__section\">.*?</section>", RegexOptions.Singleline, 5000)]
    private static partial Regex Top();

    [GeneratedRegex("<section class=\"card\">.*?</section>", RegexOptions.Singleline, 5000)]
    private static partial Regex Card();

    [GeneratedRegex("<div class=\"updates__notes\">(.*?)</div>", RegexOptions.Singleline, 5000)]
    private static partial Regex Notes();

    [GeneratedRegex("data-copy=\"([^\"]+)\"", RegexOptions.None, 5000)]
    private static partial Regex CopyButton();

    [GeneratedRegex("<input[^>]*name=\"check\"[^>]*>", RegexOptions.None, 5000)]
    private static partial Regex Box();
}
