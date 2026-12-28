using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Digests;
using Tokama.Features.Digests.Run;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Hosting;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;
using static Tokama.Tests.Features.Digests.DigestAnswers;
using static Tokama.Tests.Features.Digests.DigestHarness;

namespace Tokama.Tests.Features.Digests;

/// <summary>Leases, concurrency, crashes, what a run can cost, and what it may never write down.</summary>
public sealed class DigestClaimTests(PostgresFixture postgres) : DigestTestBase(postgres)
{
    private async Task<DigestWorld> WorldAsync()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.FourItemsAsync();
        return world;
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(5, 1)] // the last run of the day
    [InlineData(6, 0)] // none is left: one row says so
    public async Task Two_workers_make_one_digest_of_a_due_schedule(int earlier, int calls)
    {
        var world = await WorldAsync();
        for (var i = 1; i <= earlier; i++)
        {
            await world.EarlierDigestAsync(Now.AddHours(-i), DigestStatus.Failed);
        }

        var release = new TaskCompletionSource();
        using var first = DigestHarness.Create(Db, [Answer(Json(Pick("1"))) with { Before = () => release.Task }]);
        using var second = DigestHarness.Create(Db, [Answer(Json(Pick("1")))]);

        var one = first.RunAsync();
        if (calls > 0)
        {
            // The second polls while the first is in its model call, so the two runs cannot pass each other by.
            await UntilAsync(first, () => Task.FromResult(first.Handler.Requests.Count == 1));
        }

        var two = await second.RunAsync();
        release.SetResult();

        Assert.Equal(1, await one + two);
        Assert.Equal(calls, first.Handler.Requests.Count + second.Handler.Requests.Count);
        Assert.Equal(earlier + 1, (await world.DigestsAsync()).Count);
        Assert.Equal(0, await first.RunAsync());
    }

    [Fact]
    public async Task At_the_run_limit_a_slot_is_skipped_and_its_items_wait_for_the_next_digest()
    {
        var world = await WorldAsync();
        for (var i = 1; i < global::Tokama.Shared.Data.Entities.Digest.RunsPerDay; i++)
        {
            await world.EarlierDigestAsync(Now.AddHours(-i), DigestStatus.Failed);
        }

        // Neither counts: one called no model, the other is more than a day old.
        await world.EarlierDigestAsync(Now.AddMinutes(-30), DigestStatus.Skipped);
        await world.EarlierDigestAsync(Now.AddHours(-25));
        await world.ItemAsync(world.FeedA, "wren", hoursAgo: 1);
        using var harness = DigestHarness.Create(Db, [Answer(Json()), Answer(Json())]);
        await harness.RunAsync(); // the last run of the day
        Assert.Single(harness.Handler.Requests);

        await world.ItemAsync(world.FeedA, "kestrel", hoursAgo: -0.5);
        await world.SqlAsync($"UPDATE schedules SET next_due_at = {Now.AddHours(1)}");
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        var skipped = await world.DigestAsync();
        Assert.Equal((DigestStatus.Skipped, DigestErrorKinds.RunLimit), (skipped.Status, skipped.ErrorKind));
        var schedule = await world.ScheduleAsync();
        Assert.True(schedule.NextDueAt > harness.Clock.GetUtcNow());
        Assert.Null(schedule.LockedUntil);

        // Later than the 26 hours of a first window: only the window of the last good digest still holds the item.
        harness.Clock.Advance(TimeSpan.FromHours(30));
        await harness.RunAsync();

        Assert.Contains("kestrel", harness.UserMessage(1), StringComparison.Ordinal);
    }

    // Four times a day, and the 07:00 slot of the next morning. The evening slot was cut off by a restart.
    [Theory]
    [InlineData(2, true, 0)] // it crashed twice and was stopped
    [InlineData(1, false, 1)] // it crashed once and then ran, and the reader used one Run now
    public async Task A_run_that_Tokama_cut_off_takes_no_digest_from_the_reader(int abandoned, bool stopped, int runNow)
    {
        var world = await WorldAsync();
        // Yesterday's 07:00 run started a few seconds after its slot, so it is still inside the 24 hours.
        foreach (var at in new[] { Now.AddHours(-24).AddSeconds(20), Now.AddHours(-19), Now.AddHours(-14) })
        {
            await world.EarlierDigestAsync(at);
        }

        for (var i = 0; i < abandoned; i++)
        {
            await world.EarlierDigestAsync(Now.AddHours(-9).AddMinutes(21 * i), DigestStatus.Failed, AiErrorKinds.Abandoned);
        }

        await world.EarlierDigestAsync(
            Now.AddHours(-8), stopped ? DigestStatus.Failed : DigestStatus.Ok,
            stopped ? DigestErrorKinds.StoppedAfterAbandoned : null);
        for (var i = 0; i < runNow; i++)
        {
            await world.EarlierDigestAsync(Now.AddHours(-3));
        }

        await world.ItemAsync(world.FeedA, "wren", hoursAgo: 1);
        using var harness = DigestHarness.Create(Db, [Answer(Json())]);

        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        Assert.Equal(DigestStatus.Ok, (await world.DigestAsync()).Status);
    }

    [Fact]
    public async Task A_result_that_arrives_after_the_lease_is_gone_is_dropped()
    {
        var world = await WorldAsync();
        var taken = Answer(Json(Pick("1"))) with
        {
            Before = () => world.EditScheduleAsync(s => s.LockedUntil += TimeSpan.FromSeconds(1)),
        };
        using var harness = DigestHarness.Create(Db, [taken, Answer(Json(Pick("1")))]);

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Running, null), (digest.Status, digest.FinishedAt));
        Assert.Empty(await world.PicksAsync(digest.Id));
        Assert.Equal(DigestHarness.Now, (await world.ScheduleAsync()).NextDueAt);
        Assert.Contains(harness.Logs.Lines, line => line.Contains("lease lost", StringComparison.Ordinal));

        harness.Clock.Advance(TimeSpan.FromMinutes(21));
        await harness.RunAsync();

        var digests = await world.DigestsAsync();
        Assert.Equal((DigestStatus.Failed, AiErrorKinds.Abandoned), (digests[0].Status, digests[0].ErrorKind));
        Assert.Equal(DigestStatus.Ok, digests[1].Status);
    }

    [Fact]
    public async Task A_paid_result_survives_a_connection_that_died_during_the_call()
    {
        var world = await WorldAsync();
        var restart = Answer(Json(Pick("1"), Pick("2"))) with
        {
            // What a Postgres restart does to the digest host's idle connections.
            Before = () => world.SqlAsync(
                $"SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'digest-host'"),
        };
        // The name picks out the host's connections: the test's own must stay.
        using var harness = DigestHarness.Create(Db, [restart], new Dictionary<string, string?>
        {
            ["ConnectionStrings:Tokama"] = Db.ConnectionString + ";Application Name=digest-host",
        });

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, null), (digest.Status, digest.ErrorKind));
        Assert.Equal(2, (await world.PicksAsync(digest.Id)).Count);
        Assert.Single(harness.Handler.Requests);
        // The first write after the call meets the dead connection, and it is not one the run depends on.
        Assert.Contains(harness.Logs.Lines, line => line.Contains("usage not saved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_paid_result_is_saved_again_when_the_first_save_fails()
    {
        var world = await WorldAsync();
        // The connection of the first save of the picks is cut, once.
        await world.SqlAsync(
            $"""
            CREATE SEQUENCE one_fault;
            CREATE FUNCTION cut_once() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('one_fault') = 1 THEN PERFORM pg_terminate_backend(pg_backend_pid()); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER cut_once BEFORE INSERT ON picks FOR EACH ROW EXECUTE FUNCTION cut_once();
            """);
        using var harness = DigestHarness.Create(Db, [Answer(Json(Pick("1"), Pick("2")))]);

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, null), (digest.Status, digest.ErrorKind));
        Assert.Equal(2, (await world.PicksAsync(digest.Id)).Count);
        Assert.Single(harness.Handler.Requests);
        Assert.Contains(harness.Logs.Lines, line => line.Contains("trying once more", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DigestStatus.Failed, AiErrorKinds.Abandoned, true)]
    [InlineData(DigestStatus.Ok, null, false)]
    public async Task Two_abandoned_runs_in_a_row_skip_one_slot(DigestStatus before, string? error, bool stopped)
    {
        var world = await WorldAsync();
        await world.EarlierDigestAsync(DigestHarness.Now.AddHours(-2), before, error);
        await world.EarlierDigestAsync(DigestHarness.Now.AddHours(-1), DigestStatus.Running);
        using var harness = DigestHarness.Create(Db, [Answer(Json(Pick("1")))]);

        await harness.RunAsync();

        var digests = await world.DigestsAsync();
        Assert.Equal(AiErrorKinds.Abandoned, digests[1].ErrorKind);
        Assert.Equal(stopped ? DigestErrorKinds.StoppedAfterAbandoned : null, digests[2].ErrorKind);
        Assert.Equal(stopped ? 0 : 1, harness.Handler.Requests.Count);
        Assert.Equal(DigestHarness.Now.AddDays(1), (await world.ScheduleAsync()).NextDueAt);

        // The row the rule wrote breaks the streak: the next slot runs.
        harness.Clock.Advance(TimeSpan.FromDays(1));
        await world.ItemAsync(world.FeedA, "next", hoursAgo: -23);
        await harness.RunAsync();

        Assert.Equal(DigestStatus.Ok, (await world.DigestAsync()).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_trigger_is_manual_when_a_run_was_asked_for_and_the_request_is_taken(bool asked)
    {
        var world = await DigestWorld.CreateAsync(Db); // no items: the run is skipped, and still takes the request
        await world.EditScheduleAsync(s => s.NextDueAt -= TimeSpan.FromMinutes(3));
        if (asked)
        {
            await world.SqlAsync($"UPDATE schedules SET run_now_at = next_due_at");
        }

        using var harness = DigestHarness.Create(Db, [Answer(Json())]);

        await harness.RunAsync();

        Assert.Equal(asked ? DigestTrigger.Manual : DigestTrigger.Schedule, (await world.DigestAsync()).Trigger);
        Assert.Null((await world.ScheduleAsync()).RunNowAt);
    }

    [Fact]
    public async Task A_broken_schedule_is_tried_again_in_a_day()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.EditScheduleAsync(s => s.Days = []);
        using var harness = DigestHarness.Create(Db, [Answer(Json())]);

        await harness.RunAsync();

        var schedule = await world.ScheduleAsync();
        Assert.Equal((DigestHarness.Now.AddHours(24), null), (schedule.NextDueAt, schedule.LockedUntil));
    }

    [Fact]
    public async Task A_run_makes_at_most_five_requests_and_prices_each_answer_on_its_own()
    {
        var world = await WorldAsync();
        var rejecting = Answer(Json(Pick("1"), Pick("2", Unsupported)), inputTokens: 1000, outputTokens: 100);
        using var harness = DigestHarness.Create(
            Db, [StubStep.Respond("error-context-too-long"), StubStep.Respond("error-rate-limited"), rejecting]);

        var run = harness.RunAsync();
        for (var i = 0; i < 2000 && !run.IsCompleted; i++)
        {
            if (harness.Handler.Requests.Count == 2)
            {
                harness.Clock.Advance(TimeSpan.FromSeconds(1));
            }

            await Task.Delay(10, Ct);
        }

        Assert.True(run.IsCompleted, "The run did not finish.");
        await run;

        Assert.Equal(5, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, 3000, 300), (digest.Status, digest.InputTokens, digest.OutputTokens));
        var model = harness.Services.GetRequiredService<AiRegistry>().Find("anthropic")!.Models[0];
        Assert.Equal(3 * AiCost.Calculate(model, new AiUsage(1000, 100, 0, 0)), digest.CostUsd);
    }

    /// <summary>Waits for <paramref name="done"/>, moving the clock a poll of the worker every half second.</summary>
    private static async Task UntilAsync(DigestHarness harness, Func<Task<bool>> done, bool advance = true)
    {
        for (var i = 0; i < 3000; i++)
        {
            if (await done())
            {
                return;
            }

            if (advance && i % 50 == 49)
            {
                harness.Clock.Advance(TimeSpan.FromSeconds(5));
            }

            await Task.Delay(10, Ct);
        }

        Assert.Fail("It did not happen.");
    }

    [Fact]
    public async Task A_run_that_cannot_start_is_logged_and_the_worker_goes_on()
    {
        await WorldAsync();
        using var harness = DigestHarness.Create(
            Db, [Answer(Json())],
            services: s => s.AddScoped<DigestRun>(_ => throw new InvalidOperationException("secret-detail")));
        await harness.StartAsync();
        int Crashes() => harness.Logs.Lines.Count(l => l.Contains("Digest run crashed", StringComparison.Ordinal));
        await UntilAsync(harness, () => Task.FromResult(Crashes() == 1));

        harness.Clock.Advance(Schedule.RunLease);
        await UntilAsync(harness, () => Task.FromResult(Crashes() == 2));

        Assert.DoesNotContain(harness.Logs.Lines, l => l.Contains("secret-detail", StringComparison.Ordinal));
        await harness.StopAsync();
    }

    [Fact]
    public async Task Stopping_the_host_waits_for_the_runs_in_flight()
    {
        await WorldAsync();
        var release = new TaskCompletionSource();
        var slow = Answer(Json()) with { Before = () => release.Task };
        using var harness = DigestHarness.Create(Db, [slow]);
        await harness.StartAsync();
        await UntilAsync(harness, () => Task.FromResult(harness.Handler.Requests.Count == 1));

        var stop = harness.StopAsync();

        // A moment for a stop that does not wait to end; a slow machine can only make this pass.
        await Task.Delay(500, Ct);
        Assert.False(stop.IsCompleted);
        release.SetResult();
        await stop;
    }

    // The call ignores its cancellation and the clock passes what the pulse allows one turn of a worker.
    [Fact]
    public async Task A_run_that_does_not_end_makes_the_app_unhealthy_until_it_does()
    {
        await WorldAsync();
        var release = new TaskCompletionSource();
        using var harness = DigestHarness.Create(
            Db, [Answer(Json()) with { Before = () => release.Task }],
            services: s => TestHosts.KeepWorkers(s, typeof(DigestWorker)));
        harness.App.UseTokama();
        await harness.StartAsync();
        using var client = TestHosts.Client(harness.App);
        var pulse = harness.Services.GetRequiredService<WorkerPulse>();
        async Task<HttpStatusCode> HealthAsync() => (await client.GetAsync("/health", Ct)).StatusCode;
        await UntilAsync(harness, () => Task.FromResult(harness.Handler.Requests.Count == 1), advance: false);

        harness.Clock.Advance(TimeSpan.FromMinutes(47));

        Assert.Equal(["DigestWorker"], pulse.Late());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await HealthAsync());
        release.SetResult();
        await UntilAsync(harness, () => Task.FromResult(pulse.Late().Count == 0), advance: false);
        Assert.Equal(HttpStatusCode.OK, await HealthAsync());
        await harness.StopAsync();
    }

    [Fact]
    public async Task Stopping_during_a_run_leaves_it_to_be_marked_abandoned_after_the_lease()
    {
        var world = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.HangUntilCancelled(), Answer(Json())]);
        await harness.StartAsync();
        await UntilAsync(harness, () => Task.FromResult(harness.Handler.Requests.Count == 1), advance: false);

        await harness.StopAsync();

        Assert.Equal(DigestStatus.Running, (await world.DigestAsync()).Status);
        harness.Clock.Advance(Schedule.RunLease + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await harness.RunAsync());
        Assert.Contains(await world.DigestsAsync(), d => (d.Status, d.ErrorKind) == (DigestStatus.Failed, AiErrorKinds.Abandoned));
    }

    private static readonly JsonSerializerOptions _readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] _canaries =
        ["canary-key", "canary-item-title", "canary-item-text", "canary-interest", "canary-model-quote"];

    /// <summary>A repair run, and a run whose save fails: the second logs a crash.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_key_prompt_or_feed_text_reaches_a_log_or_the_run_rows(bool crash)
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.InterestsAsync(InterestsText + "- [low] canary-interest: more", DigestHarness.Now);
        var item = await world.ItemAsync(
            world.FeedA, "alpha", hoursAgo: 1, title: "The canary-item-title benchmark results",
            text: Text("canary-item-text canary-item-text"));
        var answer = Answer(Json(Pick("1"), Pick("1", "canary-model-quote is not in the item")));
        var repair = Answer(Json(Pick("9"), Pick("1", "canary-model-quote is not in the item")));
        if (crash)
        {
            // Another writer picked the same item while the model was thinking: the save hits the unique index.
            answer = answer with
            {
                Before = () => world.EarlierDigestAsync(
                    DigestHarness.Now.AddMinutes(-1), picks: new Pick { ItemId = item, Title = "Taken", PublishedAt = DigestHarness.Now }),
            };
        }

        using var harness = DigestHarness.Create(Db, crash ? [answer] : [repair]);

        await harness.RunAsync();

        var digests = await world.DigestsAsync();
        var digest = digests.Single(d => d.Provider is not null);
        Assert.Equal(crash ? DigestErrorKinds.InternalError : null, digest.ErrorKind);
        if (crash)
        {
            Assert.Contains(harness.Logs.Lines, line => line.Contains("run crashed", StringComparison.Ordinal));
            Assert.True(digest.CostUsd > 0);
            Assert.Null((await world.ScheduleAsync()).LockedUntil);
        }

        Assert.All(_canaries, canary => Assert.DoesNotContain(harness.Logs.Lines, line => line.Contains(canary, StringComparison.Ordinal)));
        await using var context = Db.NewContext();
        // Every stored column of a run, as text a canary cannot hide in.
        var stored = JsonSerializer.Serialize(
            new
            {
                Digests = await context.Digests.AsNoTracking().ToListAsync(Ct),
                Rejections = await context.DigestRejections.AsNoTracking().ToListAsync(Ct),
                Items = await context.DigestItems.AsNoTracking().ToListAsync(Ct),
            },
            _readable);
        Assert.All(_canaries, canary => Assert.DoesNotContain(canary, stored, StringComparison.Ordinal));
    }
}
