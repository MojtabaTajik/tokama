using System.Globalization;
using System.Reflection;
using Tokama.Features.DigestPage;
using Tokama.Features.Digests;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;
using Tokama.Shared.Web;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>The pure rules of <c>/today</c>: which links and tabs render, the time phrases and the sentences.</summary>
public sealed class DigestPageLogicTests
{
    [Theory]
    [InlineData("http://a.example/x", "http://a.example/x")]
    [InlineData("HTTPS://A.example/a b", "https://a.example/a%20b")]
    [InlineData("  https://a.example ", "https://a.example/")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("JaVaScRiPt:alert(1)", null)]
    [InlineData("\u0001javascript:alert(1)", null)]
    [InlineData("java\tscript:alert(1)", null)]
    [InlineData("data:text/html,<script>alert(1)</script>", null)]
    [InlineData("vbscript:x", null)]
    [InlineData("file:///etc/passwd", null)]
    [InlineData("/x", null)] // a file: address on Unix
    [InlineData("//evil.example", null)]
    [InlineData("http:/x", null)]
    [InlineData("https://", null)]
    [InlineData("https://user:pw@a.example", null)]
    [InlineData("ftp://a.example", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_web_links_render(string? url, string? href) => Assert.Equal(href, WebLink.Href(url));

    [Theory]
    [InlineData("https://a.example/feed", "a.example")]
    [InlineData("https://\u202E./", null)] // .NET drops the mark, and "https://./" does not parse
    [InlineData("javascript:alert(1)", null)]
    public void A_host_is_named_only_when_the_address_parses(string url, string? host) => Assert.Equal(host, TodayQuery.Host(url));

    [Theory]
    [InlineData("\"we are done\"", "we are done")]
    [InlineData("“we are done”", "we are done")]
    [InlineData("‘don’t stop’", "don’t stop")]
    [InlineData("'it's late'", "it's late")]
    [InlineData("The chief executive said \"we are done\"", "The chief executive said \"we are done\"")]
    [InlineData("’90s houses leak heat fast", "’90s houses leak heat fast")]
    [InlineData("“yes” or “no”", "“yes” or “no”")]
    [InlineData("‘a’ and ‘b’", "‘a’ and ‘b’")]
    [InlineData("\"", "\"")]
    [InlineData("", "")]
    public void Only_marks_around_the_whole_quote_are_dropped(string evidence, string shown) =>
        Assert.Equal(shown, QuoteMarks.Unquoted(evidence));

    [Fact]
    public void Only_plain_keys_that_are_not_the_pages_own_become_tabs_once_and_in_order()
    {
        DigestTab[] tabs =
        [
            new("home", "Home"), new("café", "Café"), new("all", "x"), new("earlier", "x"), new("read", "x"),
            new("not-picked", "x"), new("saved", "x"), new("x\" onclick=\"a", "x"), new("a b", "x"), new("-x", "x"),
            new("k\n", "x"), new(new string('k', 33), "x"), new(new string('k', 32), "Long"), new("home", "Again"),
            new("t-all", "T"), new("other", "Other"),
        ];

        Assert.Equal(
            ["home", "café", new string('k', 32), "t-all", "other"],
            TabKeys.Usable(tabs).Select(t => t.Key));
        Assert.Equal("Home", TabKeys.Usable(tabs)[0].Label);
    }

    [Theory]
    [InlineData("1", "1 minute")]
    [InlineData("600", "10 minutes")]
    [InlineData("3600", "60 minutes")]
    [InlineData("3601", "2 hours")]
    [InlineData("3660", "2 hours")] // 61 minutes
    [InlineData("86400", "24 hours")]
    [InlineData("86401", null)]
    [InlineData("0", null)]
    [InlineData("-5", null)]
    [InlineData("+5", null)]
    [InlineData(" 5", null)]
    [InlineData("1e3", null)]
    [InlineData("5.0", null)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_wait_is_read_only_within_a_day(string? wait, string? text) => Assert.Equal(text, RunNowWait.Text(wait));

    private static DateTimeOffset At(string utc) =>
        DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Theory]
    [InlineData("Europe/Amsterdam", "2026-12-21T12:00Z", "2026-12-21T17:00Z", "today at 18:00")]
    [InlineData("Europe/Amsterdam", "2026-12-21T12:00Z", "2026-12-22T06:00Z", "tomorrow at 07:00")]
    [InlineData("Europe/Amsterdam", "2026-12-21T12:00Z", "2026-12-23T06:00Z", "Wednesday at 07:00")]
    [InlineData("Europe/Amsterdam", "2026-12-21T12:00Z", "2027-01-04T06:00Z", "4 January 2027 at 07:00")]
    // New York moves to summer time on 2027-03-14.
    [InlineData("America/New_York", "2027-03-13T17:00Z", "2027-03-14T11:00Z", "tomorrow at 07:00")]
    // Just after UTC midnight it is already Tuesday afternoon in Auckland.
    [InlineData("Pacific/Auckland", "2026-12-22T00:10Z", "2026-12-22T11:30Z", "tomorrow at 00:30")]
    [InlineData("Not/AZone", "2026-12-21T12:00Z", "2026-12-22T06:00Z", "tomorrow at 06:00 UTC")]
    [InlineData("Europe/Amsterdam", "2026-12-21T12:00Z", "2026-12-21T12:00Z", null)]
    public void The_next_run_reads_by_the_readers_calendar(string zone, string now, string due, string? text) =>
        Assert.Equal(text, new DigestClock(zone, At(now)).NextRun(At(due)));

    [Theory]
    [InlineData("2026-12-21T11:59:30Z", "1 min ago")]
    [InlineData("2026-12-21T11:15Z", "45 min ago")]
    [InlineData("2026-12-21T10:00Z", "2 h ago")]
    [InlineData("2026-12-19T13:00Z", "47 h ago")]
    [InlineData("2026-12-18T12:00Z", "3 days ago")]
    [InlineData("2026-12-11T12:00Z", "11 Dec")]
    [InlineData("2025-12-11T12:00Z", "11 Dec 2025")]
    [InlineData("2026-12-21T12:30Z", "21 Dec, 13:30")]
    public void An_article_says_how_old_it_is(string published, string text) =>
        Assert.Equal(text, new DigestClock("Europe/Amsterdam", DigestPageSeed.Now).Published(At(published)));

    [Fact]
    public void Past_digests_are_named_by_the_day()
    {
        var clock = new DigestClock("Europe/Amsterdam", DigestPageSeed.Now);
        var today = At("2026-12-21T06:02Z");
        var saturday = At("2026-12-19T06:02Z");
        var old = At("2026-12-12T06:02Z");

        Assert.Equal(("Monday 21 December", "07:02"), (clock.Date(today), clock.Clock(today)));
        Assert.Equal(["Today", "Saturday", "12 December"], new[] { today, saturday, old }.Select(clock.Day));
        Assert.Equal(["07:02", "Saturday at 07:02", "12 December at 07:02"], new[] { today, saturday, old }.Select(clock.Since));
        Assert.Equal(
            ["07:02 today", "07:02 on Saturday", "07:02 on 12 December"], new[] { today, saturday, old }.Select(clock.CheckedAt));
        Assert.Equal(
            ["the digest at 07:02", "Saturday’s digest", "the digest of 12 December"],
            new[] { today, saturday, old }.Select(clock.EarlierDigest));
    }

    [Fact]
    public void The_sentences_count_in_the_singular_and_the_plural()
    {
        Assert.Equal("1 new article was left out of this digest", Wording.LeftOutTitle(1));
        Assert.Equal("There were too many new articles to rank at once.", StateCopies.For("window_too_large").Text);
        Assert.Equal(
            "Your feeds had 612 new articles, more than one digest can rank. Tokama ranked 400: the newest from each feed. " +
            "The other 212 were left out and won’t appear in later digests.",
            Wording.LeftOutBody(612, 400, 212));
        Assert.Equal("The 1 article Tokama read for this digest and left out.", Wording.NotPicked(1, feedback: false));
        Assert.Equal(
            "The 79 articles Tokama read for this digest and left out. If it missed one, press “Should have picked”. " +
            "Later digests use your answer as a weak hint.",
            Wording.NotPicked(79, feedback: true));
    }

    [Fact]
    public void Every_error_kind_has_its_own_words_and_never_shows_the_kind()
    {
        var kinds = new[] { typeof(DigestErrorKinds), typeof(AiErrorKinds) }
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.Equal(21, kinds.Count);
        Assert.All(kinds, kind =>
        {
            var copy = StateCopies.For(kind);
            Assert.NotEmpty(copy.Title + copy.Text);
            Assert.DoesNotContain(kind, copy.Title + copy.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("_", copy.Title + copy.Text, StringComparison.Ordinal);
        });
        // A kind without a row would fall back to the words for a fault of ours, which only these share.
        var ourSide = StateCopies.For("zzz_unknown");
        Assert.Equal(
            ["abandoned", "internal_error", "stopped_after_abandoned"],
            kinds.Where(k => StateCopies.For(k) == ourSide).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Too_many_articles_points_to_the_busiest_feeds() =>
        Assert.Equal(new StateLink("See your busiest feeds", "/feeds?sort=busy"), StateCopies.For("window_too_large").Link);

    [Theory]
    [InlineData("no_key", "Add your API key", "/settings/api-key", null)]
    [InlineData("no_feeds", "Add feeds", "/feeds", null)]
    [InlineData("no_interests", "Write your interests", "/interests", null)]
    [InlineData("key_invalid", "Replace your API key", "/settings/api-key", null)]
    [InlineData("key_unreadable", "Replace your API key", "/settings/api-key", null)]
    [InlineData("model_unavailable", "Replace your API key", "/settings/api-key", null)]
    [InlineData("ai_permission_denied", "Try again now", null, "/settings/api-key")]
    [InlineData("ai_quota_exhausted", "Try again now", null, "/settings/api-key")]
    [InlineData("window_too_large", "Try again now", null, "/feeds?sort=busy")]
    [InlineData("ai_refused", "Try again now", null, null)]
    [InlineData("internal_error", "Try again now", null, null)]
    public void The_action_fits_who_can_fix_it(string kind, string button, string? buttonHref, string? linkHref)
    {
        var copy = StateCopies.For(kind);

        Assert.Equal(new StateAction(button, buttonHref), copy.Button);
        Assert.Equal(linkHref, copy.Link?.Href);
    }

    [Theory]
    [InlineData("Europe/Amsterdam", "Amsterdam time")]
    [InlineData("America/New_York", "New York time")]
    [InlineData("America/Argentina/Buenos_Aires", "Buenos Aires time")]
    [InlineData("UTC", "UTC")]
    [InlineData("Not/A_Zone", "UTC")]
    public void The_zone_is_named_by_its_city(string id, string name) =>
        Assert.Equal(name, new DigestClock(id, DigestPageSeed.Now).Zone);
}
