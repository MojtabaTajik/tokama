using Microsoft.EntityFrameworkCore;
using Tokama.Features.Notifications;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Fakes;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Notifications.NotificationHarness;

namespace Tokama.Tests.Features.Notifications;

/// <summary>Which emails are sent, once, and what happens when the mail server does not take one.</summary>
public sealed class NotificationSendingTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private static readonly DateTimeOffset _finished = NotificationHarness.Now.AddMinutes(-5);

    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private async Task<List<(NotificationKind, NotificationStatus)>> KindsAsync() =>
        [.. (await RowsAsync(Db)).Select(n => (n.Kind, n.Status))];

    /// <summary>The server answers the end of every message with this.</summary>
    private static Func<string, string?> AtTheEnd(string reply) => asked => asked == "." ? reply : null;

    private const string _busy = "451 4.3.0 try again later";

    private const string _no = "554 5.7.1 no";

    private static Task RefusedYesterdayAsync(DigestWorld world) => world.SqlAsync(
        $"UPDATE api_keys SET status = 'invalid', invalid_reason = 'refused', checked_at = {NotificationHarness.Now.AddDays(-1)}");

    [Fact]
    public async Task A_ready_digest_sends_one_email_with_the_link_to_the_email_settings()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var digest = await OkAsync(world, _finished, "One", "Two");
        await world.SentAsync(digest, await world.FourItemsAsync());
        await world.SqlAsync($"UPDATE digests SET headline = 'A quiet day', items_in_window = 4, items_considered = 4 WHERE id = {digest}");
        using var harness = NotificationHarness.Create(Db);

        Assert.True(await harness.RunAsync());
        Assert.False(await harness.RunAsync());

        var message = Assert.Single(harness.Sent);
        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal(TestMail.MessageId($"tokama-notification-{row.Id}"), message.MessageId);
        Assert.Equal(TestMail.To, Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal(("Tokama", TestMail.From), (message.From.Mailboxes.Single().Name, message.From.Mailboxes.Single().Address));
        Assert.Equal("Your Tokama digest: A quiet day", message.Subject);
        Assert.Equal(
            "A quiet day\n\nTokama read 4 new articles from 2 feeds and picked 2.\n\n1. One\n2. Two\n\n"
            + "Read your digest: https://tokama.example/today\n\nYou get this email each time a digest is ready.\n"
            + "Email settings: https://tokama.example/settings/notifications#email\n",
            Text(message));
        Assert.Null(message.Headers["List-Unsubscribe"]);
        Assert.Equal((NotificationStatus.Sent, null), (row.Status, row.LockedUntil));
        Assert.Equal(harness.Clock.GetUtcNow(), row.SentAt);
    }

    [Theory]
    [InlineData("setting off")]
    [InlineData("no picks")]
    [InlineData("skipped")]
    [InlineData("older than a day")]
    public async Task No_ready_email_is_due(string why)
    {
        var world = await DigestWorld.CreateAsync(Db);
        var finished = why == "older than a day" ? NotificationHarness.Now.AddHours(-25) : _finished;
        if (why == "skipped")
        {
            await world.EarlierDigestAsync(finished, DigestStatus.Skipped, "no_new_items");
        }
        else
        {
            await OkAsync(world, finished, why == "no picks" ? [] : ["One"]);
        }

        if (why == "setting off")
        {
            await world.SqlAsync(
                $"INSERT INTO notification_settings (id, digest_ready, updated_at) VALUES (1, FALSE, {NotificationHarness.Now})");
        }

        using var harness = NotificationHarness.Create(Db);

        await harness.RunAsync();

        Assert.Empty(await RowsAsync(Db));
        Assert.Empty(harness.Sent);
    }

    [Fact]
    public async Task Only_the_newest_ok_digest_gets_a_ready_email()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished.AddMinutes(-2), "Older");
        var newest = await OkAsync(world, _finished, "Newer");
        await world.EarlierDigestAsync(_finished.AddMinutes(1), DigestStatus.Skipped, "no_new_items");
        using var harness = NotificationHarness.Create(Db);

        await harness.RunAsync();

        Assert.Equal(newest, Assert.Single(await RowsAsync(Db)).DigestId);
    }

    [Theory]
    [InlineData("emails turned off")]
    [InlineData("newer digest")]
    public async Task An_email_that_is_no_longer_true_at_the_retry_is_cancelled(string why)
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_busy);
        await harness.RunAsync();

        if (why == "emails turned off")
        {
            await world.SqlAsync($"INSERT INTO notification_settings (id, digest_ready, updated_at) VALUES (1, FALSE, {NotificationHarness.Now})");
        }
        else
        {
            await world.EarlierDigestAsync(_finished.AddMinutes(1)); // no picks: it sends nothing of its own
        }

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await harness.RunAsync();

        Assert.Single(harness.Sent);
        Assert.Equal([(NotificationKind.DigestReady, NotificationStatus.Cancelled)], await KindsAsync());
    }

    [Fact]
    public async Task A_refusal_for_now_is_tried_again_with_the_same_message_id_until_23_hours_are_over()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_busy);
        var created = harness.Clock.GetUtcNow();
        await harness.RunAsync();

        foreach (var minutes in new[] { 1, 5, 15, 60, 60 })
        {
            var sent = harness.Sent.Count;
            harness.Clock.Advance(TimeSpan.FromMinutes(minutes) - _second);
            await harness.RunAsync();
            Assert.Equal(sent, harness.Sent.Count);
            harness.Clock.Advance(_second);
            await harness.RunAsync();
            Assert.Equal(sent + 1, harness.Sent.Count);
        }

        Assert.Single(harness.Sent.Select(m => (m.MessageId, m.Subject, Text(m))).Distinct());
        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal((NotificationStatus.Pending, 6, "refused"), (row.Status, row.Attempts, row.LastError));

        var messages = harness.Sent.Count;
        harness.Clock.SetUtcNow(created.AddHours(23));
        await harness.RunAsync();

        row = Assert.Single(await RowsAsync(Db));
        Assert.Equal((NotificationStatus.Failed, "expired"), (row.Status, row.LastError));
        Assert.Equal(messages, harness.Sent.Count);
    }

    // The server may have it: sending again could deliver it twice, and a lost digest email costs little.
    [Fact]
    public async Task A_connection_that_breaks_after_the_whole_message_sends_nothing_again()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(FakeSmtp.Close);

        await harness.RunAsync();
        harness.Smtp.Respond = null;
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.RunAsync();

        Assert.Single(harness.Sent);
        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal((NotificationStatus.Failed, "unclear"), (row.Status, row.LastError));
    }

    [Fact]
    public async Task A_wait_that_would_pass_23_hours_fails_at_once()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_busy);
        var created = harness.Clock.GetUtcNow();
        await harness.RunAsync();

        harness.Clock.SetUtcNow(created.AddHours(23) - TimeSpan.FromSeconds(30));
        await harness.RunAsync();

        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal((NotificationStatus.Failed, "refused", 2), (row.Status, row.LastError, row.Attempts));
    }

    [Fact]
    public async Task Nothing_is_due_without_a_mail_account_or_for_what_finished_before_it_was_connected()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        await using (var context = Db.NewContext())
        {
            await context.MailAccounts.ExecuteUpdateAsync(set => set.SetProperty(a => a.ConnectedAt, _finished.AddSeconds(1)), Ct);
        }

        await harness.RunAsync();
        Assert.Empty(await RowsAsync(Db));

        await using (var context = Db.NewContext())
        {
            await context.MailAccounts.ExecuteDeleteAsync(Ct);
        }

        await harness.RunAsync();
        Assert.Empty(await RowsAsync(Db));
        Assert.Empty(harness.Sent);
    }

    [Fact]
    public async Task A_waiting_email_is_cancelled_when_the_mail_account_is_gone()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_busy);
        await harness.RunAsync();

        await using (var context = Db.NewContext())
        {
            await context.MailAccounts.ExecuteDeleteAsync(Ct);
        }

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await harness.RunAsync();

        Assert.Single(harness.Sent);
        Assert.Equal(NotificationStatus.Cancelled, Assert.Single(await RowsAsync(Db)).Status);
    }

    [Theory]
    [InlineData("the one that is sent and then retried")]
    [InlineData("the one behind it in the same pass")]
    public async Task A_disconnect_during_a_send_ends_the_email_that_waits(string which)
    {
        var retried = which == "the one that is sent and then retried";
        var world = await DigestWorld.CreateAsync(Db);
        await QueuedAsync(world, _finished);
        if (!retried)
        {
            await QueuedAsync(world, _finished.AddMinutes(1));
        }

        using var after = new FakeSmtp();
        using var harness = NotificationHarness.Create(Db);
        var disconnected = false;
        harness.Smtp.Respond = asked =>
        {
            if (asked != "." || disconnected)
            {
                return null;
            }

            // Disconnect, and another account, while the server still has the first email.
            disconnected = true;
            using var context = Db.NewContext();
            new MailAccountStore(context, null!, null!).DisconnectAsync(Ct).GetAwaiter().GetResult();
            TestMail.ConnectAsync(Db, after.Port).GetAwaiter().GetResult();
            return retried ? _busy : null;
        };

        await harness.RunAsync();
        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await harness.RunAsync();

        Assert.Single(harness.Sent);
        Assert.Empty(after.Messages);
        NotificationStatus[] expected = retried
            ? [NotificationStatus.Cancelled]
            : [NotificationStatus.Sent, NotificationStatus.Cancelled];
        Assert.Equal(expected, (await RowsAsync(Db)).Select(r => r.Status));
    }

    [Fact]
    public async Task A_waiting_failure_email_is_cancelled_when_a_digest_works()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await FailedAsync(world, _finished.AddMinutes(-2));
        await FailedAsync(world, _finished.AddMinutes(-1));
        await FailedAsync(world, _finished);
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_busy);
        await harness.RunAsync();

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await world.EarlierDigestAsync(harness.Clock.GetUtcNow()); // ok, and without picks: no email of its own
        await harness.RunAsync();

        Assert.Single(harness.Sent);
        Assert.Equal([(NotificationKind.DigestFailed, NotificationStatus.Cancelled)], await KindsAsync());
    }

    // The rows of the other tests are written by hand. This one reads what a real run writes.
    [Fact]
    public async Task The_digest_a_run_has_built_gets_its_ready_email()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.FourItemsAsync();
        using (var digests = DigestHarness.Create(Db, [DigestHarness.Answer(DigestAnswers.Json(DigestAnswers.Pick("1")))]))
        {
            await digests.RunAsync();
        }

        using var harness = NotificationHarness.Create(Db);

        await harness.RunAsync();

        var message = Assert.Single(harness.Sent);
        Assert.Equal("Your Tokama digest: The headline", message.Subject);
        Assert.StartsWith(
            "The headline\n\nTokama read 4 new articles from 2 feeds and picked 1.\n\n1. The alpha benchmark results\n",
            Text(message), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_email_is_not_tried_again_and_a_late_result_is_dropped()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_no);
        await harness.RunAsync();
        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal((NotificationStatus.Failed, "refused", 0), (row.Status, row.LastError, row.Attempts));

        await OkAsync(world, _finished.AddMinutes(1), "Two");
        harness.Smtp.Respond = asked =>
        {
            if (asked == ".")
            {
                // The lease ran out and another worker took the row while this one waited.
                using var context = Db.NewContext();
                context.Database.ExecuteSql($"UPDATE notifications SET locked_until = {NotificationHarness.Now.AddDays(1)} WHERE status = 'pending'");
            }

            return null;
        };
        await harness.RunAsync();

        var late = (await RowsAsync(Db))[^1];
        Assert.Equal((NotificationStatus.Pending, null), (late.Status, late.SentAt));
    }

    // The sweep queues one email of a kind, so a test that needs several to wait writes their rows. A failed digest's
    // email holds as long as no later digest is ok.
    private async Task QueuedAsync(DigestWorld world, DateTimeOffset at)
    {
        var digest = await FailedAsync(world, at);
        await using var context = Db.NewContext();
        context.Notifications.Add(new Notification
        {
            Kind = NotificationKind.DigestFailed,
            DigestId = digest,
            Status = NotificationStatus.Pending,
            NextAttemptAt = NotificationHarness.Now,
            CreatedAt = NotificationHarness.Now,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Two_workers_send_each_email_once()
    {
        var world = await DigestWorld.CreateAsync(Db, key: false);
        for (var i = 0; i < 12; i++)
        {
            await QueuedAsync(world, _finished.AddMinutes(-i));
        }

        using var smtp = new FakeSmtp();
        using var first = NotificationHarness.Create(Db, smtp);
        using var second = NotificationHarness.Create(Db, smtp);

        await Task.WhenAll(first.RunAsync(), second.RunAsync());
        while (await first.RunAsync() | await second.RunAsync())
        {
        }

        Assert.Equal(12, smtp.Messages.Count);
        Assert.Equal(12, smtp.Messages.Select(m => m.MessageId).Distinct().Count());
    }

    // A third writer holds the email's key, so both passes find no row and both write it.
    [Theory]
    [InlineData(NotificationKind.DigestReady)]
    [InlineData(NotificationKind.KeyInvalid)]
    [InlineData(NotificationKind.DigestFailed)]
    public async Task Two_passes_at_once_write_and_send_one_email(NotificationKind kind)
    {
        var world = await DigestWorld.CreateAsync(Db);
        long digest;
        if (kind == NotificationKind.DigestReady)
        {
            digest = await OkAsync(world, _finished, "One");
        }
        else if (kind == NotificationKind.KeyInvalid)
        {
            await RefusedYesterdayAsync(world);
            digest = await FailedAsync(world, _finished, "key_invalid");
        }
        else
        {
            await FailedAsync(world, _finished.AddMinutes(-2));
            await FailedAsync(world, _finished.AddMinutes(-1));
            digest = await FailedAsync(world, _finished);
        }

        using var smtp = new FakeSmtp();
        using var first = NotificationHarness.Create(Db, smtp);
        using var second = NotificationHarness.Create(Db, smtp);

        await BehindAsync(
            Db,
            holder => holder.Notifications.Add(new Notification
            {
                Kind = kind,
                DigestId = digest,
                Status = NotificationStatus.Pending,
                NextAttemptAt = NotificationHarness.Now,
                CreatedAt = NotificationHarness.Now,
            }),
            first.RunAsync,
            second.RunAsync);

        Assert.Equal(kind, Assert.Single(await RowsAsync(Db)).Kind);
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task Three_failed_digests_are_reported_once_until_one_works_again()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.SqlAsync(
            $"INSERT INTO notification_settings (id, digest_ready, updated_at) VALUES (1, FALSE, {NotificationHarness.Now})");
        using var harness = NotificationHarness.Create(Db);
        var at = NotificationHarness.Now;
        async Task<int> AfterAsync(DigestStatus status)
        {
            at = at.AddMinutes(1);
            harness.Clock.SetUtcNow(at);
            await world.EarlierDigestAsync(at, status, status == DigestStatus.Ok ? null : "ai_overloaded");
            await harness.RunAsync();
            return harness.Sent.Count;
        }

        Assert.Equal(0, await AfterAsync(DigestStatus.Failed));
        Assert.Equal(0, await AfterAsync(DigestStatus.Skipped));
        Assert.Equal(0, await AfterAsync(DigestStatus.Failed));
        Assert.Equal(1, await AfterAsync(DigestStatus.Failed)); // the setting does not stop a problem email
        Assert.Equal(1, await AfterAsync(DigestStatus.Failed));
        Assert.Equal(1, await AfterAsync(DigestStatus.Ok));
        Assert.Equal(1, await AfterAsync(DigestStatus.Failed));
        Assert.Equal(1, await AfterAsync(DigestStatus.Failed));
        Assert.Equal(2, await AfterAsync(DigestStatus.Failed));
        var message = harness.Sent[0];
        Assert.Equal("Your last 3 Tokama digests failed", message.Subject);
        Assert.Contains("Anthropic had trouble answering.", Text(message), StringComparison.Ordinal);
    }

    // The ready email was sent and no good digest came after it. It is another kind of email and holds back no failure email.
    [Fact]
    public async Task A_sent_ready_email_does_not_count_as_the_failure_email()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await OkAsync(world, _finished, "One");
        using var harness = NotificationHarness.Create(Db);
        await harness.RunAsync();
        for (var minute = 1; minute <= 3; minute++)
        {
            await FailedAsync(world, NotificationHarness.Now.AddMinutes(minute));
        }

        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.RunAsync();

        Assert.Equal(
            [(NotificationKind.DigestReady, NotificationStatus.Sent), (NotificationKind.DigestFailed, NotificationStatus.Sent)],
            await KindsAsync());
        Assert.Equal(2, harness.Sent.Count);
    }

    [Fact]
    public async Task The_failure_streak_counts_runs_from_before_the_window()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var old = NotificationHarness.Now.AddDays(-3);
        await FailedAsync(world, old);
        await FailedAsync(world, old.AddMinutes(1));
        await world.EarlierDigestAsync(old.AddMinutes(2), DigestStatus.Skipped, "no_new_items");
        await world.EarlierDigestAsync(old.AddMinutes(3), DigestStatus.Skipped, "no_new_items");
        using var harness = NotificationHarness.Create(Db);

        // Nothing of the last 24 hours: nobody is written to.
        await harness.RunAsync();
        Assert.Empty(await RowsAsync(Db));

        await FailedAsync(world, _finished);
        await harness.RunAsync();

        Assert.Equal([(NotificationKind.DigestFailed, NotificationStatus.Sent)], await KindsAsync());
    }

    [Fact]
    public async Task A_refused_key_is_reported_once_and_at_most_one_key_email_goes_out_in_24_hours()
    {
        var world = await DigestWorld.CreateAsync(Db);
        using var harness = NotificationHarness.Create(Db);
        Task RefuseAsync(DateTimeOffset savedAt, string reason = "refused") => world.SqlAsync(
            $"UPDATE api_keys SET status = 'invalid', invalid_reason = {reason}, checked_at = {savedAt}");

        // The key was refused in a repair round: the digest is ok, and it is the third thing that could go wrong.
        await RefuseAsync(NotificationHarness.Now.AddDays(-1));
        await OkAsync(world, _finished);
        await harness.RunAsync();
        await world.EarlierDigestAsync(_finished.AddMinutes(1), DigestStatus.Skipped, "no_key");
        await harness.RunAsync();

        var first = Assert.Single(harness.Sent);
        Assert.Equal("Your API key stopped working", first.Subject);
        Assert.Contains("Replace your API key: https://tokama.example/settings/api-key\n", Text(first), StringComparison.Ordinal);

        // A new key is saved and refused on the same day: no second email.
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await RefuseAsync(harness.Clock.GetUtcNow());
        await FailedAsync(world, harness.Clock.GetUtcNow(), "key_invalid");
        await harness.RunAsync();
        harness.Clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5) - _second);
        await harness.RunAsync();

        Assert.Single(harness.Sent);

        // A day after the first email, that key is still refused.
        harness.Clock.Advance(_second);
        await harness.RunAsync();

        Assert.Equal(2, harness.Sent.Count);
        Assert.Equal("Your API key stopped working", harness.Sent[1].Subject);

        // The same key, still refused a day later at another run: its one email is never repeated.
        harness.Clock.Advance(TimeSpan.FromHours(24));
        await FailedAsync(world, harness.Clock.GetUtcNow(), "key_invalid");
        await harness.RunAsync();

        Assert.Equal(2, harness.Sent.Count);

        // Another day later, a new key is saved and cannot be read.
        harness.Clock.Advance(TimeSpan.FromHours(24));
        await RefuseAsync(harness.Clock.GetUtcNow(), "unreadable");
        await FailedAsync(world, harness.Clock.GetUtcNow(), "key_unreadable");
        await harness.RunAsync();

        Assert.Equal(3, harness.Sent.Count);
        Assert.Equal("Save your API key again", harness.Sent[2].Subject);
        Assert.Contains("Save your key again: https://tokama.example/settings/api-key\n", Text(harness.Sent[2]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refused", "key_invalid")]
    [InlineData("unreadable", "key_unreadable")]
    public async Task Three_failures_that_end_at_a_key_problem_send_only_the_key_email(string reason, string errorKind)
    {
        var world = await DigestWorld.CreateAsync(Db);
        await RefusedYesterdayAsync(world);
        await world.SqlAsync($"UPDATE api_keys SET invalid_reason = {reason}");
        await FailedAsync(world, _finished.AddMinutes(-2));
        await FailedAsync(world, _finished.AddMinutes(-1));
        await FailedAsync(world, _finished, errorKind);
        using var harness = NotificationHarness.Create(Db);

        await harness.RunAsync();

        Assert.Equal([(NotificationKind.KeyInvalid, NotificationStatus.Sent)], await KindsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_problem_email_is_sent_about_a_digest_older_than_a_day(bool keyRefused)
    {
        var world = await DigestWorld.CreateAsync(Db);
        if (keyRefused)
        {
            await RefusedYesterdayAsync(world);
        }

        var old = NotificationHarness.Now.AddHours(-25);
        await FailedAsync(world, old.AddMinutes(-2));
        await FailedAsync(world, old.AddMinutes(-1));
        await FailedAsync(world, old);
        using var harness = NotificationHarness.Create(Db);

        await harness.RunAsync();

        Assert.Empty(await RowsAsync(Db));
    }

    [Theory]
    [InlineData(NotificationKind.DigestFailed)]
    [InlineData(NotificationKind.KeyInvalid)]
    public async Task A_problem_email_that_failed_does_not_count_as_sent(NotificationKind kind)
    {
        var world = await DigestWorld.CreateAsync(Db);
        if (kind == NotificationKind.KeyInvalid)
        {
            await RefusedYesterdayAsync(world);
        }

        var errorKind = kind == NotificationKind.KeyInvalid ? "key_invalid" : "ai_error";
        await FailedAsync(world, _finished.AddMinutes(-2));
        await FailedAsync(world, _finished.AddMinutes(-1));
        await FailedAsync(world, _finished, errorKind);
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_no);
        await harness.RunAsync();

        await FailedAsync(world, _finished.AddMinutes(1), errorKind);
        await harness.RunAsync();

        Assert.Equal([(kind, NotificationStatus.Failed), (kind, NotificationStatus.Failed)], await KindsAsync());
    }

    [Theory]
    [InlineData("replaced and refused again")]
    [InlineData("replaced")]
    [InlineData("deleted")]
    public async Task A_key_that_changed_cancels_the_waiting_email(string change)
    {
        var world = await DigestWorld.CreateAsync(Db);
        await RefusedYesterdayAsync(world);
        await FailedAsync(world, _finished, "key_invalid");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = AtTheEnd(_busy);
        await harness.RunAsync();

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        var now = harness.Clock.GetUtcNow();
        await (change switch
        {
            "deleted" => world.SqlAsync($"DELETE FROM api_keys"),
            "replaced" => world.SqlAsync($"UPDATE api_keys SET status = 'valid', invalid_reason = NULL, checked_at = {now}"),
            _ => world.SqlAsync($"UPDATE api_keys SET checked_at = {now}"),
        });
        if (change == "replaced and refused again")
        {
            await FailedAsync(world, now, "key_invalid"); // only a run can find that the new key is refused
        }

        await harness.RunAsync();

        Assert.Equal(NotificationStatus.Cancelled, (await RowsAsync(Db))[0].Status);
        Assert.Equal(change == "replaced and refused again" ? 2 : 1, harness.Sent.Count);
    }

    [Fact]
    public async Task No_address_text_token_or_key_reaches_a_log_or_a_row()
    {
        var world = await DigestWorld.CreateAsync(Db, "canary-address");
        var digest = await OkAsync(world, _finished, "canary-title");
        await world.SqlAsync($"UPDATE digests SET headline = 'canary-headline' WHERE id = {digest}");
        using var harness = NotificationHarness.Create(Db, to: "canary-recipient@example.test");
        harness.Smtp.Respond = asked => asked == "RCPT" ? "550 5.1.1 canary-server-words" : null;

        await harness.RunAsync();

        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal("recipient_refused", row.LastError);
        Assert.Contains(harness.Logs.Lines, line => line.Contains($"Notification {row.Id} (", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Logs.Lines, line => line.Contains("canary", StringComparison.Ordinal));
    }
}
