using System.Data.Common;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Digests;

/// <summary>
/// <c>POST /digests/run-now</c> on the real web host. Every outcome is a 303 to a page that can show it, but a press
/// that comes too soon is a 204: the page stays.
/// </summary>
public sealed class RunNowTests(PostgresFixture postgres) : DigestTestBase(postgres)
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    /// <param name="drawnMsAgo">How long before the post the page with the button was drawn; null posts no page time.</param>
    /// <param name="drawnText">Posted as the page time instead.</param>
    private static async Task<HttpResponseMessage> PostAsync(
        TokamaWebFactory factory, long userId, bool token = true, int? drawnMsAgo = 60_000, string? drawnText = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        List<KeyValuePair<string, string>> form = [];
        if (token)
        {
            form.Add(new("__RequestVerificationToken", await ApiKeyWebHarness.TokenAsync(client)));
        }

        if (drawnText is not null)
        {
            form.Add(new("drawn", drawnText));
        }
        else if (drawnMsAgo is { } ago)
        {
            var at = factory.Clock.GetUtcNow().AddMilliseconds(-ago);
            form.Add(new("drawn", at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
        }

        return await client.PostAsync("/digests/run-now", new FormUrlEncodedContent(form), Ct);
    }

    private static void AssertRedirect(string location, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(location, response.Headers.Location?.OriginalString);
    }

    private async Task<DigestWorld> WorldAsync(string name = "reader", DateTimeOffset? nextDueAt = null)
    {
        var world = await DigestWorld.CreateAsync(Db, name, feeds: false, key: false);
        await world.SqlAsync($"UPDATE schedules SET next_due_at = {nextDueAt ?? _now.AddHours(5)}");
        return world;
    }

    [Theory]
    [InlineData(5, 0)] // a later slot is pulled forward to now
    [InlineData(-1, -1)] // an overdue row keeps its place in the queue
    public async Task Run_now_makes_the_schedule_due(int dueInHours, int expectedHours)
    {
        var world = await WorldAsync(nextDueAt: _now.AddHours(dueInHours));
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        AssertRedirect("/today", await PostAsync(factory, world.UserId));

        var schedule = await world.ScheduleAsync();
        Assert.Equal((_now.AddHours(expectedHours), _now, null), (schedule.NextDueAt, schedule.RunNowAt, schedule.LockedUntil));
    }

    [Theory]
    [InlineData(DigestStatus.Ok, 4, "/today?wait=360", false)]
    [InlineData(DigestStatus.Failed, 4, "/today?wait=360", false)]
    [InlineData(DigestStatus.Running, 12, "/today", false)]
    [InlineData(DigestStatus.Running, 20, "/today", false)] // the last moment of its lease
    [InlineData(DigestStatus.Running, 21, "/today", true)] // left by a dead worker
    [InlineData(DigestStatus.Ok, 10, "/today", true)]
    [InlineData(DigestStatus.Skipped, 2, "/today", true)] // it called no model
    public async Task A_recent_or_running_digest_decides_the_answer(DigestStatus status, int minutesAgo, string location, bool queued)
    {
        var world = await WorldAsync();
        await world.EarlierDigestAsync(_now.AddMinutes(-minutesAgo), status);
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        AssertRedirect(location, await PostAsync(factory, world.UserId));

        Assert.Equal(queued ? _now : null, (await world.ScheduleAsync()).RunNowAt);
    }

    // Once a day leaves Run now 4 runs, four times a day leaves it 1.
    [Theory]
    [InlineData(1, 0, 3, "/today")]
    [InlineData(1, 0, 4, "/today?wait=75600")] // until the oldest of the four is a day old
    [InlineData(4, 4, 0, "/today")]
    [InlineData(4, 0, 1, "/today?wait=85200")]
    [InlineData(1, 5, 0, "/today")]
    [InlineData(1, 6, 0, "/today?wait=64800")] // the limit of all runs
    public async Task Run_now_leaves_the_scheduled_runs_their_part_of_the_day(int times, int scheduled, int byHand, string location)
    {
        var world = await WorldAsync();
        string[] slots = ["07:00", "10:00", "13:00", "16:00"];
        await world.EditScheduleAsync(s => s.Times = [.. slots[..times].Select(t => TimeOnly.Parse(t, CultureInfo.InvariantCulture))]);
        for (var i = 0; i < scheduled; i++)
        {
            await world.EarlierDigestAsync(_now.AddHours(-i - 1));
        }

        for (var i = 0; i < byHand; i++)
        {
            var id = await world.EarlierDigestAsync(_now.AddHours(-i) - TimeSpan.FromMinutes(i == 0 ? 20 : 0));
            await world.SqlAsync($"UPDATE digests SET trigger = 'manual' WHERE id = {id}");
        }

        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        AssertRedirect(location, await PostAsync(factory, world.UserId));

        Assert.Equal(location == "/today" ? _now : null, (await world.ScheduleAsync()).RunNowAt);
    }

    [Theory]
    [InlineData(DigestStatus.Failed, "key_invalid", 30, ApiKeyStatus.Valid, "/today", true)]
    [InlineData(DigestStatus.Failed, "key_unreadable", 30, ApiKeyStatus.Valid, "/today", true)]
    [InlineData(DigestStatus.Failed, "model_unavailable", 30, ApiKeyStatus.Valid, "/today", true)]
    [InlineData(DigestStatus.Failed, "key_invalid", -30, ApiKeyStatus.Valid, "/today?wait=540", false)] // no newer key
    [InlineData(DigestStatus.Failed, "key_invalid", 30, ApiKeyStatus.Invalid, "/today?wait=540", false)]
    [InlineData(DigestStatus.Failed, "ai_overloaded", 30, ApiKeyStatus.Valid, "/today?wait=540", false)] // not the key's fault
    [InlineData(DigestStatus.Ok, null, 30, ApiKeyStatus.Valid, "/today?wait=540", false)] // it paid for a digest
    public async Task A_run_that_failed_on_a_replaced_key_starts_no_cooldown(
        DigestStatus status, string? kind, int keySavedSecondsAfter, ApiKeyStatus keyStatus, string location, bool queued)
    {
        var world = await WorldAsync();
        var started = _now.AddMinutes(-1);
        await world.EarlierDigestAsync(started, status, kind);
        var saved = started.AddSeconds(keySavedSecondsAfter);
        await using (var context = Db.NewContext())
        {
            context.ApiKeys.Add(new ApiKey
            {
                Provider = "anthropic",
                Model = DigestWorld.Model,
                Ciphertext = [1],
                Last4 = "abcd",
                Status = keyStatus,
                InvalidReason = keyStatus == ApiKeyStatus.Invalid ? ApiKeyInvalidReason.Refused : null,
                CheckedAt = saved,
                UpdatedAt = saved,
            });
            await context.SaveChangesAsync(Ct);
        }

        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        AssertRedirect(location, await PostAsync(factory, world.UserId));

        Assert.Equal(queued ? _now : null, (await world.ScheduleAsync()).RunNowAt);
    }

    [Theory]
    [InlineData(999, null, HttpStatusCode.NoContent, false)] // the second tap of a double tap: the page stays
    [InlineData(1000, null, HttpStatusCode.SeeOther, true)]
    [InlineData(null, null, HttpStatusCode.SeeOther, false)] // no page time: the page is drawn again
    [InlineData(null, "soon", HttpStatusCode.SeeOther, false)]
    public async Task A_press_counts_a_second_after_the_page_was_drawn(
        int? milliseconds, string? text, HttpStatusCode expected, bool queued)
    {
        var world = await WorldAsync();
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        var response = await PostAsync(factory, world.UserId, drawnMsAgo: milliseconds, drawnText: text);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.SeeOther ? "/today" : null, response.Headers.Location?.OriginalString);
        Assert.Equal(queued ? _now : null, (await world.ScheduleAsync()).RunNowAt);
    }

    // The first press is held after its checks and before its write. The second press and the worker come in between:
    // without the lock on the schedule the second press queues a run, the worker does it, and the first queues another.
    [Fact]
    public async Task Two_presses_at_once_start_one_run()
    {
        // Feeds and a key, no items: each run is skipped and stored. One that stops at the setup would be stored only once.
        var world = await DigestWorld.CreateAsync(Db, "twice");
        await world.EditScheduleAsync(s => s.NextDueAt = _now.AddHours(5));
        var first = new HeldBeforeTheWrite();
        await using var factory = new TokamaWebFactory(
            Db.ConnectionString, clockStart: _now,
            testServices: services => services.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(first)));
        using var worker = DigestHarness.Create(Db, [], clock: new FakeTimeProvider(_now));

        var one = PostAsync(factory, world.UserId);
        await first.Reached.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var two = PostAsync(factory, world.UserId);
        // With the lock the second press now waits for the first; without it, it is done well within this time.
        await Task.WhenAny(two, Task.Delay(TimeSpan.FromSeconds(3), Ct));
        var between = worker.RunAsync();
        await Task.WhenAny(between, Task.Delay(TimeSpan.FromSeconds(3), Ct));
        first.Release();
        AssertRedirect("/today", await one);
        AssertRedirect("/today", await two);
        await between;
        await worker.RunAsync();
        await worker.RunAsync();

        Assert.Single(await world.DigestsAsync());
    }

    /// <summary>Holds the first command that asks for a run until the test lets it go.</summary>
    private sealed class HeldBeforeTheWrite : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("run_now_at =", StringComparison.Ordinal) && Interlocked.Increment(ref _writes) == 1)
            {
                _reached.SetResult();
                await _released.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task Without_a_schedule_the_user_is_sent_to_set_one()
    {
        var world = await WorldAsync();
        await world.SqlAsync($"DELETE FROM schedules");
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        AssertRedirect("/settings/schedule", await PostAsync(factory, world.UserId));
    }

    [Fact]
    public async Task A_post_without_a_token_or_a_user_changes_nothing()
    {
        var world = await WorldAsync();
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: _now);

        var withoutToken = await PostAsync(factory, world.UserId, token: false);
        var anonymous = await factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .PostAsync("/digests/run-now", new FormUrlEncodedContent([]), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
        Assert.NotEqual(HttpStatusCode.SeeOther, anonymous.StatusCode);
        Assert.Null((await world.ScheduleAsync()).RunNowAt);
    }
}
