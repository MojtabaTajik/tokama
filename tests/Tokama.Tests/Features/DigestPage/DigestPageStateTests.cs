using Tokama.Features.DigestPage;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>What <c>/today</c> shows when there is no digest with picks, and around Run now.</summary>
public sealed class DigestPageStateTests(TestDb db) : IClassFixture<TestDb>
{
    private static DateTimeOffset Now => DigestPageSeed.Now;

    private static bool Refreshes(TodayPage page) => page.Response.Headers.TryGetValues("Refresh", out _);

    private static bool ButtonDisabled(TodayPage page) =>
        page.Document.QuerySelector("form[action='/digests/run-now'] button")!.HasAttribute("disabled");

    [Fact]
    public async Task Before_the_first_digest_the_page_says_when_it_comes()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();

        var page = await reader.GetAsync();

        Assert.Equal("Your first digest arrives tomorrow at 07:00", page.TextOf(".empty-state__title"));
        Assert.Equal("tomorrow at 07:00", page.TextOf(".empty-state__title .mark"));
        Assert.Equal(1, page.Count(".mascot"));
        Assert.Contains("shell--moment", page.Document.Body!.ClassName!, StringComparison.Ordinal);
        Assert.False(ButtonDisabled(page));
        Assert.Equal(1, page.Count("main a[href='/settings/schedule']"));
        Assert.Empty(page.Tabs);
    }

    [Fact]
    public async Task Without_a_schedule_no_line_names_a_time()
    {
        var reader = await DigestPageSeed.CreateAsync(db, schedule: false);
        await reader.ReadyAsync();

        var first = await reader.GetAsync();
        await reader.DigestAsync(DigestStatus.Failed, "ai_error");
        var failed = await reader.GetAsync();

        Assert.Equal("No digest yet", first.TextOf(".empty-state__title"));
        Assert.Equal(0, first.Count("main a[href='/settings/schedule']"));
        Assert.Equal("Anthropic was too busy to answer. Nothing is wrong on your side.", failed.TextOf(".empty-state__reason"));
    }

    [Theory]
    [InlineData("running for two minutes", true)]
    [InlineData("first run asked 30 seconds ago", true)]
    [InlineData("run asked after a good digest", true)]
    [InlineData("run asked five minutes ago", true)]
    [InlineData("a good digest and a due time that passed", false)]
    public async Task Ranking_shows_while_a_run_is_under_way_or_waiting_briefly(string situation, bool running)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        if (situation != "first run asked 30 seconds ago" && situation != "running for two minutes")
        {
            await reader.PickAsync(await reader.DigestAsync(started: Now.AddDays(-1)), 1, "Yesterday");
        }

        switch (situation)
        {
            case "running for two minutes":
                await reader.DigestAsync(DigestStatus.Running, started: Now.AddMinutes(-2));
                break;
            case "first run asked 30 seconds ago":
            case "run asked after a good digest":
                await reader.SqlAsync($"UPDATE schedules SET run_now_at = {Now.AddSeconds(-30)}");
                break;
            case "run asked five minutes ago":
                await reader.SqlAsync($"UPDATE schedules SET run_now_at = {Now.AddMinutes(-5)}");
                break;
            default:
                await reader.SqlAsync($"UPDATE schedules SET next_due_at = {Now.AddMinutes(-1)}");
                break;
        }

        var page = await reader.GetAsync("/today?wait=480");

        Assert.Equal(running, page.TextOf("main").StartsWith("Ranking your feeds now", StringComparison.Ordinal));
        Assert.Equal(running, Refreshes(page));
        if (running)
        {
            Assert.Equal("15", page.Response.Headers.GetValues("Refresh").Single());
            Assert.Contains("shell--moment", page.Document.Body!.ClassName!, StringComparison.Ordinal);
            Assert.Equal(0, page.Count("main form, [role=tablist]"));
        }
    }

    [Fact]
    public async Task A_request_no_worker_took_is_said_so_and_cannot_be_sent_again()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "This morning");
        await reader.ReadyAsync();
        await reader.SqlAsync(
            $"UPDATE schedules SET run_now_at = {Now.AddMinutes(-5).AddSeconds(-1)}");

        var page = await reader.GetAsync("/today?wait=480");

        Assert.False(Refreshes(page));
        Assert.True(ButtonDisabled(page));
        Assert.Equal([Wording.StillWaiting], page.Texts("form [role=status]"));
        Assert.Equal(1, page.Count("#panel-all article"));
    }

    [Fact]
    public async Task A_run_that_outlived_its_lease_reads_as_failed_and_stops_reloading()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync(DigestStatus.Running, started: Now.AddMinutes(-21));

        var page = await reader.GetAsync();

        Assert.False(Refreshes(page));
        Assert.Equal("The digest at 12:39 didn’t work", page.TextOf(".empty-state__title"));
        Assert.StartsWith("Something went wrong on Tokama’s side.", page.TextOf(".empty-state__reason"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("key_invalid", "The digest at 07:02 didn’t work", "")]
    [InlineData("key_unreadable", "The digest at 07:02 didn’t work", "")]
    [InlineData("model_unavailable", "The digest at 07:02 didn’t work", "")]
    [InlineData("ai_overloaded", "The digest at 07:02 didn’t work", " Tokama tries again tomorrow at 07:00.")]
    [InlineData("ai_quota_exhausted", "The digest at 07:02 didn’t work", " Tokama tries again tomorrow at 07:00.")]
    [InlineData("window_too_large", "The digest at 07:02 didn’t work", " Tokama tries again tomorrow at 07:00.")]
    public async Task With_no_digest_to_keep_the_page_says_why_there_is_none(string kind, string title, string tail)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.FeedAsync("Old Loaf", FeedStatus.Gone);
        await reader.InterestsAndKeyAsync(Now.AddDays(-3));
        // A failed run can carry counts; the page reads them only on a digest that worked.
        await reader.DigestAsync(DigestStatus.Failed, kind, considered: 40, dropped: 5);

        var page = await reader.GetAsync();

        Assert.Equal(title, page.TextOf(".empty-state__title"));
        Assert.Equal(StateCopies.For(kind).Text + tail, page.TextOf(".empty-state__reason"));
        Assert.Empty(page.Tabs);
        Assert.Contains("Old Loaf isn’t updating", page.TextOf("#panel-all"), StringComparison.Ordinal);
        Assert.DoesNotContain(kind, page.Html, StringComparison.Ordinal);
        Assert.Equal(0, page.Count("details, .page__head, .digest-page > .notice"));
        var button = StateCopies.For(kind).Button!;
        if (button.Href is null)
        {
            Assert.Equal(button.Label, page.TextOf("form[action='/digests/run-now'] button"));
        }
        else
        {
            Assert.Equal(button.Label, page.TextOf($"#panel-all a.button[href='{button.Href}']"));
        }
    }

    [Theory]
    [InlineData(1, true, "Tokama checked your feed at 07:02 today. It hasn’t published anything since Saturday’s digest.")]
    [InlineData(2, false, "Tokama checked your 2 feeds at 07:02 today. None has published anything in the last day.")]
    public async Task Nothing_new_names_the_feeds_and_the_last_digest(int feeds, bool earlier, string text)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        for (var i = 0; i < feeds; i++)
        {
            await reader.FeedAsync();
        }

        await reader.FeedAsync(follow: false); // a feed that is not followed is not counted
        await reader.InterestsAndKeyAsync();
        if (earlier)
        {
            await reader.DigestAsync(started: Now.AddDays(-2));
        }

        await reader.DigestAsync(DigestStatus.Skipped, "no_new_items");

        var page = await reader.GetAsync();

        // With an earlier digest to keep, the words are a note above it; without one they are the page.
        Assert.Equal(text + " Next digest: tomorrow at 07:00.", page.TextOf(earlier ? ".notice__text" : ".empty-state__reason"));
        Assert.Empty(page.Tabs);
        Assert.Equal(0, page.Count("main form"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_digest_without_picks_points_to_what_was_left_out(bool listed)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(headline: null, considered: 1);
        if (listed)
        {
            await reader.SentAsync(digest, await reader.ItemAsync(feed, "Left out"));
        }
        else
        {
            await reader.SqlAsync($"UPDATE digests SET items_considered = 0 WHERE id = {digest}");
        }

        var page = await reader.GetAsync();

        Assert.Equal("Monday 21 December 07:02", page.TextOf("h1"));
        Assert.Equal("Nothing made the cut today", page.TextOf(".empty-state__title"));
        Assert.StartsWith(
            listed ? "Tokama read 1 new article from 1 feed." : "Tokama read 0 new articles.",
            page.TextOf(".empty-state__reason"), StringComparison.Ordinal);
        Assert.Equal(listed ? 1 : 0, page.Count("a.button[href='#not-picked']"));
        Assert.Equal(listed ? ["all", "not-picked"] : [], page.Tabs);
        Assert.Equal(1, page.Count("a[href='/interests'].button, .empty-state__actions a[href='/interests']"));
    }

    [Fact]
    public async Task Feeds_that_stopped_are_named_under_the_summary()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.InterestsAndKeyAsync();
        await reader.FeedAsync("Not followed", FeedStatus.Failing, follow: false);
        var digest = await reader.DigestAsync(considered: 1);
        await reader.PickAsync(digest, 1, "A pick");
        // The notice speaks of later digests: this one can hold an article of a feed that failed since.
        var working = await reader.FeedAsync("Working");
        await reader.SentAsync(digest, await reader.ItemAsync(working, "Sent"));
        await reader.SqlAsync($"UPDATE feeds SET title = 'Was working' WHERE id = {working}");

        var none = await reader.GetAsync();
        await reader.FeedAsync(title: null, FeedStatus.Gone, "https://gone.example/feed/" + Guid.NewGuid());
        var one = await reader.GetAsync();
        await reader.FeedAsync("Failing", FeedStatus.Failing);
        var two = await reader.GetAsync();

        Assert.Equal(0, none.Count(".notice:not([hidden])"));
        Assert.Equal(
            "gone.example isn’t updating, so its new articles can’t reach your digests. See why",
            one.TextOf(".page__head .notice"));
        Assert.Equal(
            "2 of your feeds aren’t updating, so their new articles can’t reach your digests. See which",
            two.TextOf(".page__head .notice"));
        Assert.Equal("/feeds", two.Document.QuerySelector(".notice a")!.GetAttribute("href"));
    }

    [Theory]
    [InlineData("?wait=480", "You can run another digest in 8 minutes.")]
    [InlineData("?wait=30", "You can run another digest in 1 minute.")]
    [InlineData("?wait=0", null)]
    [InlineData("?wait=3601", "You can run another digest in 2 hours.")]
    [InlineData("?wait=86401", null)]
    [InlineData("?wait=abc", null)]
    public async Task A_cooldown_disables_the_button_and_says_for_how_long(string query, string? line)
    {
        // Before the first digest, under a digest and under a failed one.
        Func<DigestPageSeed, Task>[] states =
        [
            first => first.ReadyAsync(),
            async full =>
            {
                await full.PickAsync(await full.DigestAsync(), 1, "A pick");
                await full.ReadyAsync();
            },
            failed => failed.DigestAsync(DigestStatus.Failed, "timeout"),
        ];
        foreach (var state in states)
        {
            await DigestPageSeed.ResetAsync(db);

            var reader = await DigestPageSeed.CreateAsync(db);
            await state(reader);

            var page = await reader.GetAsync("/today" + query);

            Assert.Equal(line is not null, ButtonDisabled(page));
            Assert.Equal(line is null ? [] : [line], page.Texts("form [role=status]"));
        }
    }
}
