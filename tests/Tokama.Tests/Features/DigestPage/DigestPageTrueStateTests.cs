using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>The page says only what is still true: a cause the reader removed, and "today".</summary>
public sealed class DigestPageTrueStateTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _runNowForm = "form[action='/digests/run-now']";
    private const string _ready = "Ready for your next digest";
    private const string _next = " Next digest: tomorrow at 07:00.";
    private const string _replace = "Replace your API key to get digests";

    private static DateTimeOffset Now => DigestPageSeed.Now;

    /// <summary>10:15 in Amsterdam, after the morning's digest.</summary>
    private static DateTimeOffset Failed => new(2026, 12, 21, 9, 15, 0, TimeSpan.Zero);

    private async Task SaveKeyAsync(
        DigestPageSeed reader, DateTimeOffset at, ApiKeyStatus status = ApiKeyStatus.Valid,
        ApiKeyInvalidReason reason = ApiKeyInvalidReason.Refused)
    {
        await using var context = db.NewContext();
        context.ApiKeys.Add(new ApiKey
        {
            Provider = "anthropic",
            Model = "a-model",
            Ciphertext = [1],
            Last4 = "abcd",
            Status = status,
            InvalidReason = status == ApiKeyStatus.Invalid ? reason : null,
            CheckedAt = at,
            UpdatedAt = at,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static Task InterestsAsync(DigestPageSeed reader, string text, DateTimeOffset at) =>
        reader.SqlAsync($"INSERT INTO interests (text, saved_at) VALUES ({text}, {at})");

    /// <summary>Everything a run needs except a key.</summary>
    private static async Task FollowAndWriteAsync(DigestPageSeed reader)
    {
        await reader.FeedAsync();
        await InterestsAsync(reader, "- Running", Now);
    }

    /// <summary>The same news above a kept digest.</summary>
    private static void AssertReadyNotice(TodayPage page, string text)
    {
        Assert.Equal(_ready, page.TextOf(".notice__title"));
        Assert.Equal(text + _next, page.TextOf(".notice__text"));
        Assert.Equal(1, page.Count($".notice__actions {_runNowForm}"));
    }

    private static void AssertReady(TodayPage page, string text)
    {
        Assert.Equal(_ready, page.TextOf(".empty-state__title"));
        Assert.Equal(text + _next, page.TextOf(".empty-state__reason"));
        Assert.Equal(1, page.Count(_runNowForm));
        Assert.Equal(1, page.Count($"{_runNowForm} button.button--primary:not([disabled])"));
        Assert.Equal(0, page.Count(".empty-state a"));
    }

    [Theory]
    [InlineData("no key", "Add your API key to get digests", "Tokama ranks your feeds with your own Claude API key, and none is saved.")]
    [InlineData("refused", _replace, "Anthropic refused your saved API key, so Tokama can’t rank your feeds.")]
    [InlineData("unreadable", _replace, "Tokama couldn’t read your saved API key. Save it again and you’re back.")]
    [InlineData("no feeds", "Add a feed to get digests", "There’s nothing to rank until you follow at least one feed.")]
    [InlineData("no interests", "Tell Tokama what you care about", "Your interests list is empty, so there’s nothing to rank against.")]
    [InlineData(null, null, null)]
    public async Task While_something_a_run_needs_is_missing_no_next_digest_is_named(string? missing, string? title, string? text)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "Kept");
        // Today's run made nothing; its own words name the next try when one can come.
        await reader.DigestAsync(DigestStatus.Failed, "ai_overloaded", Failed);
        if (missing != "no key")
        {
            await SaveKeyAsync(reader, Failed, missing is "refused" or "unreadable" ? ApiKeyStatus.Invalid : ApiKeyStatus.Valid,
                missing == "unreadable" ? ApiKeyInvalidReason.Unreadable : ApiKeyInvalidReason.Refused);
        }

        if (missing != "no feeds")
        {
            await reader.FeedAsync();
        }

        if (missing != "no interests")
        {
            await InterestsAsync(reader, "- Running", Now);
        }

        var failed = await reader.GetAsync();

        // Under a failed run of another kind, and under the run that found the thing missing.
        await reader.DigestAsync(DigestStatus.Skipped, missing switch { "no feeds" => "no_feeds", "no interests" => "no_interests", _ => "no_key" }, Failed.AddMinutes(1));
        var skipped = await reader.GetAsync();

        if (missing is null)
        {
            Assert.EndsWith(" Tokama tries again tomorrow at 07:00.", failed.TextOf(".notice__text"), StringComparison.Ordinal);
            Assert.EndsWith(" Next digest: tomorrow at 07:00.", failed.TextOf(".digest-page__next"), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(title, skipped.TextOf(".notice__title"));
        Assert.Equal(text, skipped.TextOf(".notice__text"));
        foreach (var page in new[] { failed, skipped })
        {
            Assert.DoesNotContain("tries again", page.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Next digest", page.Text, StringComparison.Ordinal);
            Assert.Equal("That’s everything for today.", page.TextOf(".digest-page__next"));
        }

        // After a run that went well too.
        await reader.PickAsync(await reader.DigestAsync(started: Failed.AddMinutes(2)), 1, "Newer");
        var good = await reader.GetAsync();
        Assert.Equal(title, good.TextOf(".notice__title"));
        Assert.Equal(0, good.Count(_runNowForm));

        // And when the failed run is all there is.
        await reader.SqlAsync($"DELETE FROM digests WHERE status <> 'failed'");
        var first = await reader.GetAsync();
        Assert.EndsWith(" didn’t work", first.TextOf(".empty-state__title"), StringComparison.Ordinal);
        Assert.DoesNotContain("tries again", first.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_model_that_is_gone_names_no_time_until_the_key_is_saved_again()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "Kept");
        await reader.DigestAsync(DigestStatus.Failed, "model_unavailable", Failed);
        await reader.FeedAsync();
        await reader.InterestsAndKeyAsync(Failed.AddMinutes(-1));

        var stuck = await reader.GetAsync();
        await reader.SqlAsync($"UPDATE api_keys SET updated_at = {Failed.AddMinutes(5)}");
        var saved = await reader.GetAsync();

        Assert.DoesNotContain("Next digest", stuck.Text, StringComparison.Ordinal);
        AssertReadyNotice(saved, "Your API key is saved.");
        Assert.EndsWith(_next, saved.TextOf(".digest-page__next"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no_new_items")]
    [InlineData("run_limit")]
    public async Task After_a_quiet_or_limited_run_what_is_missing_comes_first(string kind)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "Kept");
        await reader.DigestAsync(DigestStatus.Skipped, kind, Failed);
        await reader.ReadyAsync();
        var complete = await reader.GetAsync();
        await reader.SqlAsync($"UPDATE api_keys SET status = 'invalid', invalid_reason = 'refused'");

        var refused = await reader.GetAsync();

        var own = complete.TextOf(".notice__title");
        Assert.Equal(1, complete.Count(".digest-page > .notice--info"));
        Assert.Equal(1, complete.Count(_runNowForm));
        Assert.Equal(_replace, refused.TextOf(".notice__title"));
        Assert.Equal(0, refused.Count(_runNowForm));
        Assert.DoesNotContain(own, refused.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_refused_key_a_later_time_today_does_not_keep_the_day_open()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "Kept");
        await reader.SqlAsync($"UPDATE schedules SET next_due_at = {Now.AddHours(2)}");
        await FollowAndWriteAsync(reader);
        await SaveKeyAsync(reader, Failed);
        var ready = await reader.GetAsync();
        await reader.SqlAsync($"UPDATE api_keys SET status = 'invalid', invalid_reason = 'refused'");

        var refused = await reader.GetAsync();

        Assert.StartsWith("That’s everything for now. Next digest: ", ready.TextOf(".digest-page__next span"), StringComparison.Ordinal);
        Assert.Equal("That’s everything for today.", refused.TextOf(".digest-page__next"));
        Assert.DoesNotContain("Next digest", refused.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("key_invalid")]
    [InlineData("key_unreadable")]
    [InlineData("model_unavailable")]
    public async Task A_key_saved_after_the_run_removes_the_cause(string kind)
    {
        var before = await DigestPageSeed.CreateAsync(db);
        await before.DigestAsync(DigestStatus.Failed, kind, Failed);
        await SaveKeyAsync(before, Failed.AddMinutes(-1));
        var tooEarly = await before.GetAsync();
        await DigestPageSeed.ResetAsync(db);
        var refused = await DigestPageSeed.CreateAsync(db);
        await refused.DigestAsync(DigestStatus.Failed, kind, Failed);
        await SaveKeyAsync(refused, Failed.AddMinutes(5), ApiKeyStatus.Invalid);
        var stillRefused = await refused.GetAsync();
        await DigestPageSeed.ResetAsync(db);
        var saved = await DigestPageSeed.CreateAsync(db);
        await saved.DigestAsync(DigestStatus.Failed, kind, Failed);
        await FollowAndWriteAsync(saved);
        var none = await saved.GetAsync();
        await SaveKeyAsync(saved, Failed.AddMinutes(5));

        var gone = await saved.GetAsync();

        foreach (var page in new[] { none, tooEarly, stillRefused })
        {
            Assert.NotEqual(_ready, page.TextOf(".empty-state__title"));
            Assert.Equal(1, page.Count("a.button--primary[href='/settings/api-key'], " + _runNowForm));
        }

        AssertReady(gone, "Your API key is saved.");
    }

    [Fact]
    public async Task A_first_feed_removes_the_cause_of_no_feeds()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync();
        await reader.DigestAsync(DigestStatus.Skipped, "no_feeds", Failed);
        await SaveKeyAsync(reader, Failed.AddDays(-1));
        await InterestsAsync(reader, "- Running", Now);
        await reader.FeedAsync(follow: false);
        var holds = await reader.GetAsync();
        await reader.FeedAsync();

        var gone = await reader.GetAsync();

        Assert.Equal("Add a feed to get digests", holds.TextOf(".notice__title"));
        Assert.Equal("There’s nothing to rank until you follow at least one feed.", holds.TextOf(".notice__text"));
        Assert.Equal("Add feeds", holds.TextOf(".notice__actions a[href='/feeds']"));
        Assert.Equal(0, holds.Count(_runNowForm));
        AssertReadyNotice(gone, "You follow feeds now.");
    }

    [Fact]
    public async Task Current_interests_with_text_remove_the_cause_of_no_interests()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync();
        await reader.DigestAsync(DigestStatus.Skipped, "no_interests", Failed);
        await InterestsAsync(reader, "- Home energy", Now.AddDays(-2));
        await InterestsAsync(reader, " \n\t ", Now.AddDays(-1)); // the current row is blank
        await SaveKeyAsync(reader, Failed.AddDays(-1));
        await reader.FeedAsync();
        var holds = await reader.GetAsync();
        await InterestsAsync(reader, "- Running", Now);

        var gone = await reader.GetAsync();

        Assert.Equal("Tell Tokama what you care about", holds.TextOf(".notice__title"));
        Assert.Equal(0, holds.Count(_runNowForm));
        AssertReadyNotice(gone, "Your interests are saved.");
    }

    [Fact]
    public async Task The_missing_key_sentence_claims_nothing_else()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync();
        await reader.DigestAsync(DigestStatus.Skipped, "no_key", Failed);

        var page = await reader.GetAsync();

        Assert.Equal(
            "Tokama ranks your feeds with your own Claude API key, and none is saved.", page.TextOf(".notice__text"));
    }

    [Fact]
    public async Task Above_a_kept_digest_a_missing_key_is_asked_for_before_ready()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync();
        await reader.DigestAsync(DigestStatus.Skipped, "no_feeds", Failed);
        await FollowAndWriteAsync(reader); // the cause of the skip is gone, and no key is saved

        var page = await reader.GetAsync();

        Assert.Equal("Add your API key to get digests", page.TextOf(".notice__title"));
        Assert.Equal("Add your API key", page.TextOf(".notice__actions a[href='/settings/api-key']"));
        Assert.Equal(0, page.Count(_runNowForm));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replaced_key_puts_the_only_run_now_above_the_kept_digest(bool picks)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync();
        if (picks)
        {
            await reader.PickAsync(digest, 1, "Kept");
        }

        await reader.DigestAsync(DigestStatus.Failed, "key_invalid", Failed);
        await FollowAndWriteAsync(reader);
        var holds = await reader.GetAsync();
        await SaveKeyAsync(reader, Failed.AddMinutes(5));

        var gone = await reader.GetAsync();

        Assert.Equal("Replace your API key", holds.TextOf(".notice__actions a"));
        // The notice says to replace the key first, so the page offers no run.
        Assert.Equal(0, holds.Count(_runNowForm));
        Assert.Equal(1, gone.Count(".digest-page > .notice--info"));
        AssertReadyNotice(gone, "Your API key is saved.");
        Assert.Equal(1, gone.Count(_runNowForm));
    }

    [Theory]
    [InlineData("saved", false, false, "Tell Tokama what you care about", "Your interests list is empty")]
    [InlineData("saved", true, false, "Add a feed to get digests", "follow at least one feed")]
    [InlineData("saved", true, true, _ready, "Your API key is saved.")]
    // The refused-key words are for "no_key" only: the run that was refused keeps its own.
    [InlineData("refused", true, true, "The digest at 10:16 didn’t work", "Anthropic refused your API key")]
    public async Task Ready_is_said_only_when_nothing_a_run_needs_is_missing(
        string key, bool interests, bool feed, string title, string says)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync(DigestStatus.Failed, "key_invalid", Failed);
        await SaveKeyAsync(reader, Failed.AddMinutes(5), key == "saved" ? ApiKeyStatus.Valid : ApiKeyStatus.Invalid);

        if (interests)
        {
            await InterestsAsync(reader, "- Running", Now);
        }

        // A feed that nobody follows is no feed to rank.
        await reader.FeedAsync(follow: feed);

        var page = await reader.GetAsync();

        Assert.Equal(title, page.TextOf(".empty-state__title"));
        Assert.Contains(says, page.TextOf(".empty-state__reason"), StringComparison.Ordinal);
        Assert.EndsWith(
            title == _ready ? _next : title.EndsWith("didn’t work", StringComparison.Ordinal) ? " Digests start again when you replace it." : ".",
            page.TextOf(".empty-state__reason"), StringComparison.Ordinal);
        Assert.Equal(title == _ready, page.Text.Contains("Next digest", StringComparison.Ordinal));
        Assert.Equal(title == _ready ? 1 : 0, page.Count(_runNowForm));
        Assert.DoesNotContain("none is saved", page.TextOf(".empty-state__reason"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ApiKeyInvalidReason.Refused, "Anthropic refused your saved API key, so Tokama can’t rank your feeds.")]
    [InlineData(ApiKeyInvalidReason.Unreadable, "Tokama couldn’t read your saved API key. Save it again and you’re back.")]
    public async Task A_refused_key_is_a_warning_above_the_kept_digest(ApiKeyInvalidReason reason, string says)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "Kept");
        await reader.DigestAsync(DigestStatus.Skipped, "no_key", Failed);
        await SaveKeyAsync(reader, Failed.AddDays(-1), ApiKeyStatus.Invalid, reason);

        var page = await reader.GetAsync();

        Assert.Equal(1, page.Count(".digest-page > .notice--warn"));
        Assert.Equal(_replace, page.TextOf(".notice__title"));
        Assert.Equal(says, page.TextOf(".notice__text"));
        Assert.Equal("Replace your API key", page.TextOf(".notice__actions a[href='/settings/api-key']"));
    }

    [Theory]
    [InlineData("no_key", "refused", true, 0)]
    [InlineData("no_key", "saved", false, 0)] // "Add a feed"
    [InlineData("no_key", "saved", true, 1)] // "Ready": the notice has the form
    [InlineData("no_new_items", "saved", true, 1)] // no button on the notice: the end of the list has it
    public async Task Under_a_notice_the_end_of_the_list_offers_a_run_only_when_one_can_work(
        string kind, string key, bool feed, int forms)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "Kept");
        await reader.DigestAsync(DigestStatus.Skipped, kind, Failed);
        await SaveKeyAsync(reader, Failed.AddMinutes(5), key == "saved" ? ApiKeyStatus.Valid : ApiKeyStatus.Invalid);
        await InterestsAsync(reader, "- Running", Now);
        if (feed)
        {
            await reader.FeedAsync();
        }

        var page = await reader.GetAsync();

        Assert.Equal(forms, page.Count(_runNowForm));
        Assert.Equal(kind == "no_new_items" ? 1 : 0, page.Count($".digest-page__end {_runNowForm}"));
        Assert.Equal(kind == "no_new_items", page.Text.Contains("Run one now ranks only", StringComparison.Ordinal));
        Assert.Contains("That’s everything", page.TextOf(".digest-page__next"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, null, "Add a feed to get digests", "/feeds")]
    [InlineData(false, false, "saved", "Add a feed to get digests", "/feeds")]
    [InlineData(true, false, null, "Tell Tokama what you care about", "/interests")]
    [InlineData(true, true, null, "Add your API key to get digests", "/settings/api-key")]
    [InlineData(true, true, "refused", _replace, "/settings/api-key")]
    [InlineData(true, true, "unreadable", _replace, "/settings/api-key")]
    [InlineData(true, true, "saved", "Your first digest arrives tomorrow at 07:00", null)]
    public async Task Before_the_first_digest_it_is_announced_only_when_one_can_come(
        bool feed, bool interests, string? key, string title, string? href)
    {
        // The schedule runs from sign-up on, so a run that only said what was missing changes nothing.
        foreach (var skipped in new[] { null, "no_key", "no_feeds", "no_interests" })
        {
            await DigestPageSeed.ResetAsync(db);
            var reader = await DigestPageSeed.CreateAsync(db);
            if (skipped is not null)
            {
                await reader.DigestAsync(DigestStatus.Skipped, skipped, Failed);
            }

            if (feed)
            {
                await reader.FeedAsync();
            }

            if (interests)
            {
                await InterestsAsync(reader, "- Running", Now);
            }

            if (key is not null)
            {
                await SaveKeyAsync(
                    reader, Failed, key == "saved" ? ApiKeyStatus.Valid : ApiKeyStatus.Invalid,
                    key == "unreadable" ? ApiKeyInvalidReason.Unreadable : ApiKeyInvalidReason.Refused);
            }

            var page = await reader.GetAsync();

            Assert.Equal(title, page.TextOf(".empty-state__title"));
            Assert.Equal(1, page.Count(".empty-state .mascot"));
            Assert.Equal(href is null ? 1 : 0, page.Count(_runNowForm));
            Assert.Equal(href is null ? 1 : 0, page.Count(".empty-state a[href='/settings/schedule']"));
            Assert.Equal(href is null, page.Text.Contains("arrives", StringComparison.Ordinal));
            Assert.Equal(href is null, page.Text.Contains("Times are in Amsterdam time.", StringComparison.Ordinal));
            Assert.DoesNotContain("Next digest", page.Text, StringComparison.Ordinal);
            if (href is not null)
            {
                Assert.Equal(1, page.Count($".empty-state__actions a.button--primary.button--lg[href='{href}']"));
                Assert.Equal(1, page.Count(".empty-state__actions a"));
            }
        }
    }

    [Theory]
    [InlineData(17, "today at 18:00", "That’s everything for now.", "Nothing made the cut")]
    [InlineData(30, "tomorrow at 07:00", "That’s everything for today.", "Nothing made the cut today")]
    [InlineData(11, null, "That’s everything for today.", "Nothing made the cut today")] // overdue: not "another today"
    [InlineData(23.5, "tomorrow at 00:30", "That’s everything for today.", "Nothing made the cut today")] // still the 21st in UTC
    public async Task Today_is_said_only_when_no_other_digest_comes_today(double dueInUtcHours, string? next, string end, string title)
    {
        var due = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero).AddHours(dueInUtcHours);
        async Task<TodayPage> PageAsync(bool picks)
        {
            await DigestPageSeed.ResetAsync(db);
            var reader = await DigestPageSeed.CreateAsync(db);
            var digest = await reader.DigestAsync();
            if (picks)
            {
                await reader.PickAsync(digest, 1, "A pick");
            }

            await reader.ReadyAsync();
            await reader.SqlAsync($"UPDATE schedules SET next_due_at = {due}");
            return await reader.GetAsync();
        }

        var withPicks = await PageAsync(picks: true);
        var without = await PageAsync(picks: false);

        Assert.Equal(next is null ? end : $"{end} Next digest: {next}.", withPicks.TextOf(".digest-page__next span"));
        Assert.Equal(title, without.TextOf(".empty-state__title"));
    }
}
