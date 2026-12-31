using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>A run that makes no digest never takes one off the page.</summary>
public sealed class DigestPageKeptTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _runNowForm = "form[action='/digests/run-now']";
    private const string _note = "Run one now ranks only";

    private static DateTimeOffset Now => DigestPageSeed.Now;

    /// <summary>10:15 in Amsterdam, after the morning's digest.</summary>
    private static DateTimeOffset Later => new(2026, 12, 21, 9, 15, 0, TimeSpan.Zero);

    /// <summary>A digest with two picks and one article left out.</summary>
    private async Task<(DigestPageSeed Reader, long Digest)> KeptAsync(DateTimeOffset? started = null)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        await reader.InterestsAndKeyAsync(Now.AddDays(-3));
        var digest = await reader.DigestAsync(started: started, considered: 1);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Left out"));
        await reader.PickAsync(digest, 1, "First");
        await reader.PickAsync(digest, 2, "Second", p => p.Tab = "running");
        return (reader, digest);
    }

    private static void AssertPicksStay(TodayPage page)
    {
        Assert.Equal(["First", "Second"], page.Texts("#panel-all .digest-page-pick__title"));
        Assert.Equal(["A summary.", "A summary."], page.Texts("#panel-all .digest-page-pick__summary"));
        Assert.Equal(2, page.Texts("[data-side-panel] blockquote").Count);
        Assert.Equal("The headline", page.TextOf(".page__lead"));
        Assert.Equal(["all", "home", "running", "not-picked"], page.Tabs); // nothing of it is "Earlier"
        Assert.StartsWith("notice ", page.Document.QuerySelector(".digest-page")!.FirstElementChild!.ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_new_is_a_quiet_note_above_the_digest()
    {
        var (reader, _) = await KeptAsync();
        await reader.DigestAsync(DigestStatus.Skipped, "no_new_items", Later);

        var page = await reader.GetAsync();

        AssertPicksStay(page);
        var notice = ".digest-page > .notice";
        Assert.Equal("notice notice--info notice--block", page.Document.QuerySelector(notice)!.ClassName);
        Assert.Equal("Nothing new since your last digest", page.TextOf($"{notice} .notice__title"));
        Assert.Equal(
            "Tokama checked your feed at 10:16 today. It hasn’t published anything since the digest at 07:02. " +
            "Next digest: tomorrow at 07:00.",
            page.TextOf($"{notice} .notice__text"));
        Assert.Equal(0, page.Count(".notice__actions"));
        Assert.Equal(1, page.Count(_runNowForm));
        Assert.Equal(1, page.Count($".digest-page__end {_runNowForm}"));
        Assert.Contains(_note + " what your feeds have published since 07:02.", page.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DigestStatus.Failed, "ai_overloaded", "Anthropic was too busy")]
    [InlineData(DigestStatus.Running, null, "Something went wrong on Tokama’s side")] // outlived its lease
    public async Task A_run_to_try_again_puts_the_only_run_now_in_the_note(DigestStatus status, string? kind, string text)
    {
        var (reader, _) = await KeptAsync();
        await reader.DigestAsync(status, kind, Later);

        var page = await reader.GetAsync("/today?wait=480");

        AssertPicksStay(page);
        Assert.Equal(1, page.Count(".digest-page > .notice--warn"));
        Assert.StartsWith("The digest at 10:", page.TextOf(".notice__title"), StringComparison.Ordinal);
        Assert.EndsWith(" didn’t work", page.TextOf(".notice__title"), StringComparison.Ordinal);
        Assert.StartsWith(text, page.TextOf(".notice__text"), StringComparison.Ordinal);
        Assert.Equal(1, page.Count(_runNowForm));
        Assert.Equal(1, page.Count($".notice__actions {_runNowForm} button.button--primary[disabled]"));
        Assert.Equal(["You can run another digest in 8 minutes."], page.Texts(".notice__actions [role=status]"));
        Assert.Equal("That’s everything for today. Next digest: tomorrow at 07:00.", page.TextOf(".digest-page__end .digest-page__next"));
        Assert.DoesNotContain(_note, page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_to_replace_is_a_link_in_the_note_and_the_only_thing_to_press()
    {
        var (reader, _) = await KeptAsync();
        await reader.DigestAsync(DigestStatus.Failed, "key_invalid", Later);
        await reader.SqlAsync($"UPDATE api_keys SET status = 'invalid', invalid_reason = 'refused'");

        var page = await reader.GetAsync();

        AssertPicksStay(page);
        Assert.Equal("Replace your API key", page.TextOf(".notice__actions a.button--primary[href='/settings/api-key']"));
        Assert.Equal(0, page.Count(_runNowForm));
        Assert.DoesNotContain(_note, page.Text, StringComparison.Ordinal);
        Assert.Equal("That’s everything for today.", page.TextOf(".digest-page__end .digest-page__next"));
        Assert.Equal(1, page.Count(".button--primary") - page.Count("[data-side-panel] .button--primary"));
    }

    [Fact]
    public async Task A_digest_without_picks_stays_too_and_the_next_time_is_named_once()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();
        await reader.DigestAsync(considered: 0);
        await reader.DigestAsync(DigestStatus.Skipped, "no_new_items", Later);

        var page = await reader.GetAsync();

        Assert.Equal("Nothing made the cut today", page.TextOf(".empty-state__title"));
        Assert.Equal(1, page.Count(".digest-page > .notice"));
        Assert.Equal(2, page.Text.Split("Next digest").Length);
    }

    [Fact]
    public async Task The_newest_good_digest_is_kept_with_its_own_day_on_the_page()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(started: DigestPageSeed.ThisMorning.AddDays(-3)), 1, "Older");
        await reader.PickAsync(await reader.DigestAsync(started: DigestPageSeed.ThisMorning.AddDays(-1)), 1, "Newer");
        await reader.DigestAsync(DigestStatus.Failed, "timeout", Later);

        var page = await reader.GetAsync();

        Assert.Equal(["Newer"], page.Texts("#panel-all .digest-page-pick__title"));
        Assert.Equal("Sunday 20 December 07:03", page.TextOf("h1"));
        Assert.StartsWith("That’s everything in this digest.", page.TextOf(".digest-page__next"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_first_tab_of_a_digest_without_picks_is_named_by_its_day()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(started: DigestPageSeed.ThisMorning.AddDays(-1), considered: 1);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Left out"));
        await reader.DigestAsync(DigestStatus.Skipped, "no_new_items", Later);

        var page = await reader.GetAsync();

        Assert.Equal(["Sunday", "Not picked"], page.Texts("[role=tab]"));
    }

    [Theory]
    [InlineData(19)]
    [InlineData(20)] // the last moment of its lease
    public async Task A_run_inside_its_lease_reads_as_ranking(int minutes)
    {
        var (reader, _) = await KeptAsync();
        await reader.DigestAsync(DigestStatus.Running, started: Now.AddMinutes(-minutes));

        var page = await reader.GetAsync();

        Assert.Equal("Ranking your feeds now", page.TextOf(".empty-state__title"));
    }

    [Fact]
    public async Task A_queued_run_covers_the_kept_digest_until_it_ends()
    {
        var (reader, _) = await KeptAsync();
        await reader.DigestAsync(DigestStatus.Failed, "timeout", Later);
        await reader.SqlAsync($"UPDATE schedules SET run_now_at = {Now.AddSeconds(-30)}");

        var page = await reader.GetAsync();

        Assert.Equal("Ranking your feeds now", page.TextOf(".empty-state__title"));
        Assert.Equal(0, page.Count(".digest-page > .notice, article"));
    }

    [Theory]
    [InlineData(0, "That’s everything for today.", "Nothing made the cut today")]
    [InlineData(1, "That’s everything in this digest.", "Nothing made the cut")]
    public async Task A_digest_of_another_day_does_not_say_today(int daysAgo, string end, string title)
    {
        var (reader, _) = await KeptAsync(DigestPageSeed.ThisMorning.AddDays(-daysAgo));
        var full = await reader.GetAsync();
        await reader.SqlAsync($"DELETE FROM digests");
        await reader.DigestAsync(started: DigestPageSeed.ThisMorning.AddDays(-daysAgo));
        var none = await reader.GetAsync();

        Assert.Equal($"{end} Next digest: tomorrow at 07:00.", full.TextOf(".digest-page__next span"));
        Assert.Equal(title, none.TextOf(".empty-state__title"));
    }

    [Fact]
    public async Task Since_the_last_digest_counts_only_a_run_that_made_one()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();
        await reader.DigestAsync(started: Now.AddDays(-2));
        await reader.DigestAsync(DigestStatus.Failed, "timeout", Now.AddDays(-1));
        await reader.DigestAsync(DigestStatus.Skipped, "no_new_items", Later);

        var page = await reader.GetAsync();

        Assert.Contains("since Saturday’s digest.", page.TextOf(".notice__text"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_request_no_worker_took_is_said_so_before_the_first_digest()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();
        await reader.SqlAsync($"UPDATE schedules SET run_now_at = {Now.AddMinutes(-10)}");

        var page = await reader.GetAsync();

        Assert.StartsWith("Your first digest arrives", page.TextOf(".empty-state__title"), StringComparison.Ordinal);
        Assert.Equal(1, page.Count($"{_runNowForm} button[disabled]"));
        Assert.Equal([Tokama.Features.DigestPage.Wording.StillWaiting], page.Texts("form [role=status]"));
    }

    [Fact]
    public async Task Read_lists_the_newest_digest_first_and_a_state_with_nothing_set_is_still_unread()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: Now.AddDays(-2));
        await reader.StateAsync(await reader.PickAsync(older, 1, "Older read"), read: true);
        var newer = await reader.DigestAsync(started: Now.AddDays(-1));
        await reader.StateAsync(await reader.PickAsync(newer, 2, "Newer second"), read: true);
        await reader.StateAsync(await reader.PickAsync(newer, 1, "Newer first"), read: true);
        await reader.StateAsync(await reader.PickAsync(newer, 3, "Undone")); // a row with nothing set
        await reader.PickAsync(await reader.DigestAsync(), 1, "Current");

        var page = await reader.GetAsync();

        Assert.Equal(["Newer first", "Newer second", "Older read"], page.Texts("#panel-read .row__title"));
        Assert.Equal(["Undone"], page.Texts("#panel-earlier .row__title"));
    }
}
