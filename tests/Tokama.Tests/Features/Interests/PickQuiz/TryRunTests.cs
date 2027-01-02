using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Digests.Run;
using Tokama.Features.Digests.Window;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>Tries from the press to the saved result, through the real worker, ranking and provider.</summary>
public sealed class TryRunTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private const string _changed = "## AI\n- [high] LLM evaluations: how models are measured\n- [med] Local models\n";
    private const string _other = "## AI\n- [high] Local models\n";

    private static DateTimeOffset Now => DigestHarness.Now;

    private static StubStep Picks(params string[] ids) => DigestHarness.Answer(DigestAnswers.Json(
        [.. ids.Select(id => DigestAnswers.Pick(id, "what was tried, what it cost"))]));

    /// <summary>A saved list, a key and a finished quiz of 20 articles.</summary>
    private async Task SeedAsync()
    {
        await DigestWorld.CreateAsync(Db);
        await Db.EmptyAsync("schedules"); // or a started host would build a digest
        await QuizSeed.InsertAsync(Db, picked: 12, leftOut: 30, Now.AddDays(-2));
        await using var context = Db.NewContext();
        await QuizStore.StartAsync(context, 0, Now, Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, (bool?)true), Ct);
    }

    private static async Task<TryStart> StartAsync(DigestHarness harness, string text)
    {
        await using var scope = harness.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TryStore>().StartAsync(1, text, Ct);
    }

    private static TryWorker Worker(DigestHarness harness) =>
        harness.Services.GetServices<IHostedService>().OfType<TryWorker>().Single();

    private static async Task DrainAsync(DigestHarness harness)
    {
        var passes = 0;
        while (await Worker(harness).RunDueAsync(Ct) > 0)
        {
            Assert.True(++passes < 10);
        }
    }

    private async Task<List<InterestTry>> TriesAsync()
    {
        await using var context = Db.NewContext();
        return await context.InterestTries.AsNoTracking().OrderBy(t => t.Id).ToListAsync(Ct);
    }

    private async Task<List<QuizArticle>> ArticlesAsync()
    {
        await using var context = Db.NewContext();
        return await context.QuizArticles.AsNoTracking().OrderBy(a => a.Position).ToListAsync(Ct);
    }

    private async Task SqlAsync(FormattableString sql)
    {
        await using var context = Db.NewContext();
        await context.Database.ExecuteSqlAsync(sql, Ct);
    }

    private static string WithoutInterests(string body)
    {
        var (from, to) = (body.IndexOf("<interests>", StringComparison.Ordinal),
            body.IndexOf("</interests>", StringComparison.Ordinal));
        // In the body the tags may be escaped.
        if (from < 0)
        {
            (from, to) = (body.IndexOf("\\u003Cinterests\\u003E", StringComparison.Ordinal),
                body.IndexOf("\\u003C/interests\\u003E", StringComparison.Ordinal));
        }

        Assert.True(from >= 0 && to > from);
        return body[..from] + body[to..];
    }

    [Fact]
    public async Task A_first_try_runs_the_saved_list_and_then_the_changed_one_on_the_same_articles()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1", "2"), Picks("3")]);

        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _changed)).Kind);
        Assert.Equal([TryStatus.Queued, TryStatus.Waiting], (await TriesAsync()).Select(t => t.Status));
        await DrainAsync(harness);

        var requests = harness.Handler.Requests;
        Assert.Equal(2, requests.Count);
        Assert.NotEqual(requests[0].Body, requests[1].Body);
        Assert.Equal(WithoutInterests(requests[0].Body), WithoutInterests(requests[1].Body));
        var tries = await TriesAsync();
        Assert.All(tries, t => Assert.Equal((TryStatus.Ok, null), (t.Status, t.ErrorKind)));
        Assert.All(tries, t => Assert.True(t.CalledAt is not null && t.CostUsd > 0 && t.InputTokens > 0));
        Assert.Equal((null, tries[0].Id), (tries[0].BaselineId, tries[1].BaselineId));
        Assert.Equal((DigestAnswers.InterestsText, _changed, 1L), (tries[0].Text, tries[1].Text, tries[1].BaseId));
        Assert.Equal([1, 2], tries[0].Picks.Select(p => p.Position));
        Assert.Equal([new TryPick(3, DigestAnswers.Topic)], tries[1].Picks);
        await using var context = Db.NewContext();
        Assert.Equal(1, await context.Interests.CountAsync(Ct));
        Assert.Equal(1, await context.Digests.CountAsync(Ct));
    }

    [Fact]
    public async Task The_model_gets_nothing_of_the_answers_or_of_what_a_digest_picked()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await StartAsync(harness, _changed);
        await DrainAsync(harness);
        var titles = (await ArticlesAsync()).Select(a => a.Title).ToList();

        await Db.EmptyAsync("interest_tries");
        await SqlAsync($"""
            UPDATE pick_quiz_articles SET answer = 1 - answer, picked = 1 - picked, topic = 'canary-topic',
                digest_started_at = digest_started_at + 3600000000
            """);
        await StartAsync(harness, _changed);
        await DrainAsync(harness);

        var bodies = harness.Handler.Requests.Select(r => r.Body).ToList();
        Assert.Equal(4, bodies.Count);
        Assert.Equal(bodies.Take(2), bodies.Skip(2));
        Assert.All(bodies, body => Assert.DoesNotContain("canary", body, StringComparison.Ordinal));
        Assert.All(titles, title => Assert.Contains(title, harness.UserMessage(0), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stored_run_is_not_made_again()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1")]);
        await StartAsync(harness, _changed);
        await DrainAsync(harness);

        // Another text: the saved list has run.
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _other)).Kind);
        await DrainAsync(harness);
        Assert.Equal(3, harness.Handler.Requests.Count);

        // The first text once more: shown, free, and now the open try.
        Assert.Equal(TryStartKind.Shown, (await StartAsync(harness, _changed)).Kind);
        await DrainAsync(harness);
        Assert.Equal(3, harness.Handler.Requests.Count);
        var open = Assert.Single(await TriesAsync(), t => t.BaselineId is not null && t.ClosedAt is null);
        Assert.Equal((_changed, TryStatus.Ok, null, 0m), (open.Text, open.Status, open.CalledAt, open.CostUsd));
        Assert.Equal([1], open.Picks.Select(p => p.Position));

        // A list that ran as a try and was saved then needs no run of its own.
        await DigestWorld.For(Db).InterestsAsync(_other, Now);
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _changed + "- [low] Tools\n")).Kind);
        await DrainAsync(harness);
        Assert.Equal(4, harness.Handler.Requests.Count);

        // A list saved without ever running needs one, and the old baseline says nothing about it.
        await DigestWorld.For(Db).InterestsAsync(_changed + "- [low] News\n", Now.AddMinutes(1));
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _changed)).Kind);
        await DrainAsync(harness);
        Assert.Equal(6, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task A_stored_result_is_shown_without_a_usable_key_and_the_open_one_adds_no_row()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1")]);
        await StartAsync(harness, _changed);
        await DrainAsync(harness);
        await SqlAsync($"UPDATE api_keys SET status = 'invalid', invalid_reason = 'refused'");

        Assert.Equal(TryStartKind.Shown, (await StartAsync(harness, _changed)).Kind);
        Assert.Equal(2, (await TriesAsync()).Count);
        Assert.Equal(new TryStart(TryStartKind.NoKey, AiErrorKinds.KeyInvalid), await StartAsync(harness, _other));

        // Made from another version of the list, the next save checks against that one.
        await using (var scope = harness.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<TryStore>();
            Assert.Equal(TryStartKind.Shown, (await store.StartAsync(2, _changed, Ct)).Kind);
        }

        var tries = await TriesAsync();
        Assert.Equal((3, 2L), (tries.Count, tries[2].BaseId));
        Assert.Equal(2, harness.Handler.Requests.Count);
        await Db.EmptyAsync("api_keys");
        Assert.Equal(new TryStart(TryStartKind.NoKey, AiErrorKinds.NoKey), await StartAsync(harness, _changed));
    }

    [Theory]
    [InlineData("a new quiz")]
    [InlineData("another model")]
    public async Task A_run_of_another_quiz_or_model_is_not_reused(string change)
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1")]);
        await StartAsync(harness, _changed);
        await DrainAsync(harness);
        if (change == "a new quiz")
        {
            await QuizSeed.InsertAsync(Db, picked: 12, leftOut: 30, Now.AddHours(-1), "later ");
            await using var context = Db.NewContext();
            var old = await context.Quizzes.Select(q => q.Id).SingleAsync(Ct);
            await QuizStore.StartAsync(context, old, Now, Ct);
            Assert.NotEqual(old, await context.Quizzes.Select(q => q.Id).SingleAsync(Ct));
            await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, (bool?)true), Ct);
        }
        else
        {
            // The catalog offers one model, so the stored runs are made another one's.
            await SqlAsync($"UPDATE interest_tries SET model = 'an-earlier-model'");
        }

        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _changed)).Kind);
        await DrainAsync(harness);

        Assert.Equal(4, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task A_press_that_has_nothing_to_start_writes_nothing()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks()]);

        Assert.Equal(TryStartKind.NothingToTry, (await StartAsync(harness, DigestAnswers.InterestsText)).Kind);
        await SqlAsync($"UPDATE api_keys SET model = 'gone'");
        Assert.Equal(
            new TryStart(TryStartKind.NoKey, AiErrorKinds.ModelUnavailable), await StartAsync(harness, _changed));
        await SqlAsync($"UPDATE api_keys SET model = {DigestWorld.Model}, status = 'invalid', invalid_reason = 'refused'");
        Assert.Equal(new TryStart(TryStartKind.NoKey, AiErrorKinds.KeyInvalid), await StartAsync(harness, _changed));
        await Db.EmptyAsync("api_keys");
        Assert.Equal(new TryStart(TryStartKind.NoKey, AiErrorKinds.NoKey), await StartAsync(harness, _changed));
        harness.Clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(TryStartKind.Unavailable, (await StartAsync(harness, _changed)).Kind);

        Assert.Empty(await TriesAsync());
    }

    [Fact]
    public async Task Two_presses_at_once_queue_one_try()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks()]);

        var presses = await Task.WhenAll(
            Task.Run(() => StartAsync(harness, _changed), Ct), Task.Run(() => StartAsync(harness, _changed), Ct));

        Assert.Equal([TryStartKind.Started, TryStartKind.UnderWay], presses.Select(p => p.Kind).Order());
        Assert.Equal(TryStartKind.Busy, (await StartAsync(harness, _other)).Kind);
        Assert.Equal(2, (await TriesAsync()).Count);
    }

    [Fact]
    public async Task A_failed_baseline_makes_no_second_call_and_the_try_still_counts()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.Respond("error-credit-balance")]);
        await StartAsync(harness, _changed);

        await DrainAsync(harness);

        Assert.Single(harness.Handler.Requests);
        var tries = await TriesAsync();
        Assert.All(tries, t => Assert.Equal((TryStatus.Failed, AiErrorKinds.AiQuotaExhausted), (t.Status, t.ErrorKind)));
        Assert.Null(tries[1].CalledAt);

        await AddCountedAsync(TryStore.TriesPerDay - 1, Now);
        Assert.Equal(TryStartKind.LimitReached, (await StartAsync(harness, _other)).Kind);
    }

    [Fact]
    public async Task A_run_that_finds_no_usable_key_sends_nothing_and_does_not_count()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await StartAsync(harness, _changed);
        await SqlAsync($"UPDATE api_keys SET model = 'gone'");

        await DrainAsync(harness);

        Assert.Empty(harness.Handler.Requests);
        Assert.All(await TriesAsync(), t => Assert.Equal(
            (TryStatus.Failed, AiErrorKinds.ModelUnavailable, null), (t.Status, t.ErrorKind, t.CalledAt)));
        await SqlAsync($"UPDATE api_keys SET model = {DigestWorld.Model}");
        await AddCountedAsync(TryStore.TriesPerDay - 1, Now);
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _other)).Kind);
    }

    /// <summary>Finished tries that called the model, one minute apart, the newest at <paramref name="newest"/>.</summary>
    private async Task AddCountedAsync(int count, DateTimeOffset newest)
    {
        await using var context = Db.NewContext();
        context.InterestTries.AddRange(Enumerable.Range(0, count).Select(i => new InterestTry
        {
            QuizId = 99, // of an earlier quiz: the limit spans them all
            BaselineId = 9999,
            Status = TryStatus.Ok,
            CreatedAt = newest.AddMinutes(-i),
            CalledAt = newest.AddMinutes(-i),
        }));
        await context.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task The_tenth_try_of_a_day_may_start_and_the_eleventh_waits()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await AddCountedAsync(TryStore.TriesPerDay - 1, Now.AddHours(-1));
        var oldest = Now.AddHours(-1).AddMinutes(-8);

        // The tenth needs two runs and counts as one.
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _changed)).Kind);
        await DrainAsync(harness);
        Assert.Equal(
            new TryStart(TryStartKind.LimitReached, FreeAt: oldest.AddHours(24)), await StartAsync(harness, _other));
        // A stored result costs nothing, so the limit does not stop it.
        Assert.Equal(TryStartKind.Shown, (await StartAsync(harness, _changed)).Kind);

        harness.Clock.Advance(oldest.AddHours(24) - Now);
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness, _other)).Kind);
    }

    [Fact]
    public async Task A_first_try_that_fails_after_its_baseline_was_paid_counts()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1")]);
        await StartAsync(harness, _changed);
        Assert.Equal(1, await Worker(harness).RunDueAsync(Ct));
        await SqlAsync($"UPDATE api_keys SET model = 'gone'");
        await DrainAsync(harness);
        Assert.Equal([TryStatus.Ok, TryStatus.Failed], (await TriesAsync()).Select(t => t.Status));
        Assert.Single(harness.Handler.Requests);
        await SqlAsync($"UPDATE api_keys SET model = {DigestWorld.Model}");

        await AddCountedAsync(TryStore.TriesPerDay - 1, Now);

        Assert.Equal(TryStartKind.LimitReached, (await StartAsync(harness, _other)).Kind);
    }

    [Fact]
    public async Task A_free_copy_and_a_try_that_fails_without_a_call_of_its_own_do_not_count()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1")]);
        await AddCountedAsync(TryStore.TriesPerDay - 2, Now);
        await StartAsync(harness, _changed);
        await DrainAsync(harness); // the ninth
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        // Fails before its call, on the baseline that was made for the ninth.
        await StartAsync(harness, _other);
        await SqlAsync($"UPDATE api_keys SET model = 'gone'");
        await DrainAsync(harness);
        await SqlAsync($"UPDATE api_keys SET model = {DigestWorld.Model}");
        Assert.Equal(TryStartKind.Shown, (await StartAsync(harness, _changed)).Kind);

        var tenth = await StartAsync(harness, _other);

        Assert.Equal(TryStartKind.Started, tenth.Kind);
    }

    [Fact]
    public async Task A_run_that_was_under_way_at_a_restart_is_never_made_again()
    {
        await SeedAsync();
        using (var first = DigestHarness.Create(Db, [StubStep.HangUntilCancelled()]))
        {
            await StartAsync(first, _changed);
            using var stop = new CancellationTokenSource();
            var pass = Worker(first).RunDueAsync(stop.Token);
            while (first.Handler.Requests.Count == 0)
            {
                Assert.False(pass.IsCompleted);
                await Task.Delay(10, Ct);
            }

            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
        }

        Assert.NotNull((await TriesAsync())[0].CalledAt);
        using var second = DigestHarness.Create(Db, [Picks()]);
        await DrainAsync(second);

        Assert.Empty(second.Handler.Requests);
        Assert.All(await TriesAsync(), t => Assert.Equal(
            (TryStatus.Failed, AiErrorKinds.Abandoned), (t.Status, t.ErrorKind)));
    }

    [Fact]
    public async Task A_run_that_was_claimed_but_not_called_at_a_restart_is_made_once()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks("1")]);
        await StartAsync(harness, _changed);
        // What a process leaves that stops right after its claim.
        await SqlAsync($"UPDATE interest_tries SET locked_until = {long.MaxValue} WHERE status = 'queued'");

        Assert.Equal(1, await Worker(harness).RunDueAsync(Ct));

        Assert.Single(harness.Handler.Requests);
        Assert.Equal([TryStatus.Ok, TryStatus.Queued], (await TriesAsync()).Select(t => t.Status));
    }

    [Fact]
    public async Task A_called_run_whose_lease_ran_out_is_neither_claimed_nor_marked_again()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await StartAsync(harness, _changed);
        await SqlAsync($"UPDATE interest_tries SET locked_until = 1, called_at = 1 WHERE status = 'queued'");

        // The claim itself refuses it, before anything ends it.
        var claimer = harness.Services.GetRequiredService<WorkClaimer>();
        Assert.Empty(await claimer.ClaimAsync(TryWorker.Claim, 1, TryWorker.Lease, Ct));
        await using (var scope = harness.Services.CreateAsyncScope())
        {
            var lease = (await TriesAsync())[0].LockedUntil!.Value;
            var store = scope.ServiceProvider.GetRequiredService<TryStore>();
            Assert.False(await store.MarkCalledAsync(new WorkClaim((await TriesAsync())[0].Id, lease), Ct));
        }

        await DrainAsync(harness);

        Assert.Empty(harness.Handler.Requests);
        Assert.All(await TriesAsync(), t => Assert.Equal(AiErrorKinds.Abandoned, t.ErrorKind));
    }

    [Fact]
    public async Task A_paid_answer_that_could_not_be_saved_is_not_paid_for_again()
    {
        await SeedAsync();
        // Both attempts to save the answer fail; the pass after them can write again.
        var first = new DbFault("interest_tries", () => DbFaults.DiskFull()) { Setting = "status" };
        var second = new DbFault("interest_tries", () => DbFaults.DiskFull()) { Setting = "status" };
        using var harness = DigestHarness.Create(Db, [Picks("1")], services: services =>
            services.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(first, second)));
        await StartAsync(harness, _changed);

        Assert.Equal(0, await Worker(harness).RunDueAsync(Ct));
        Assert.True(first.Happened && second.Happened);
        await DrainAsync(harness);

        Assert.Single(harness.Handler.Requests);
        Assert.All(await TriesAsync(), t => Assert.Equal(
            (TryStatus.Failed, AiErrorKinds.Abandoned), (t.Status, t.ErrorKind)));
    }

    [Fact]
    public async Task A_try_reads_of_an_article_what_a_digests_ranking_reads_of_its_item()
    {
        await SeedAsync();
        var item = (await ArticlesAsync())[0].ItemId;
        var longer = string.Join(' ', Enumerable.Repeat("more words", 500));
        await SqlAsync($"UPDATE items SET text = {longer}, author = 'Ada Invented' WHERE id = {item}");
        // A quiz of an earlier release kept a short copy.
        await SqlAsync($"UPDATE pick_quiz_articles SET excerpt = 'short'");
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await using var scope = harness.Services.CreateAsyncScope();
        var digest = await scope.ServiceProvider.GetRequiredService<DigestStore>().ItemsAsync(
            new WindowSelection([new WindowCandidate(item, 0, "", null, Now, true, Now)], 1, 0, Excerpt.MaxChars, new Dictionary<long, List<long>>()), Ct);

        await StartAsync(harness, _changed);
        await DrainAsync(harness);

        var read = digest[0].Ranking;
        var article = (await ArticlesAsync())[0];
        Assert.InRange(read.Summary.Length, 1400, Excerpt.MaxChars);
        Assert.Equal((read.Summary, "Ada Invented", read.Title, read.Source), (article.Excerpt, article.Author, article.Title, article.Source));
        Assert.Contains(read.Summary, harness.UserMessage(0), StringComparison.Ordinal);
        Assert.Contains(read.Summary, harness.UserMessage(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_later_try_reads_the_same_text_when_the_item_is_pruned()
    {
        await SeedAsync();
        var item = (await ArticlesAsync())[0].ItemId;
        await SqlAsync($"UPDATE pick_quiz_articles SET excerpt = 'short'");
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await StartAsync(harness, _changed);
        await DrainAsync(harness);
        var stored = (await ArticlesAsync())[0].Excerpt;

        await SqlAsync($"DELETE FROM items WHERE id = {item}");
        await StartAsync(harness, _other);
        await DrainAsync(harness);

        Assert.Equal(QuizSeed.Excerpt, stored);
        Assert.Contains(stored, harness.UserMessage(2), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Before_the_first_try_the_price_counts_the_text_that_will_be_sent()
    {
        await SeedAsync();
        await SqlAsync($"UPDATE pick_quiz_articles SET excerpt = 'short'");
        using var harness = DigestHarness.Create(Db, [Picks()]);
        await using var scope = harness.Services.CreateAsyncScope();
        var ranking = scope.ServiceProvider.GetRequiredService<ITrialRanking>();
        await using var context = Db.NewContext();
        var quiz = await context.Quizzes.SingleAsync(Ct);
        var articles = await ArticlesAsync();
        await QuizStore.RefreshAsync(context, articles, Ct);
        var before = TryStore.Request(quiz, articles, "anthropic", DigestWorld.Model, _changed);

        await StartAsync(harness, _changed);
        var sent = TryStore.Request(quiz, await ArticlesAsync(), "anthropic", DigestWorld.Model, _changed);

        Assert.Equal(ranking.Estimate(sent, promptCached: false), ranking.Estimate(before, promptCached: false));
        Assert.Contains(before.Articles, a => a.Text == QuizSeed.Excerpt);
    }

    [Theory]
    [InlineData("the ranking is off")]
    [InlineData("the quiz is gone")]
    public async Task A_run_that_cannot_be_made_fails_without_a_call(string why)
    {
        await SeedAsync();
        var off = why == "the ranking is off";
        using var harness = DigestHarness.Create(
            Db, [Picks()], off ? new Dictionary<string, string?> { ["Digests:Enabled"] = "false" } : null);
        await StartAsync(harness, _changed);
        if (!off)
        {
            await Db.EmptyAsync("pick_quizzes");
        }

        await DrainAsync(harness);

        Assert.Empty(harness.Handler.Requests);
        Assert.All(await TriesAsync(), t => Assert.Equal(
            (TryStatus.Failed, "internal_error", null), (t.Status, t.ErrorKind, t.CalledAt)));
    }

    [Fact]
    public async Task The_started_app_makes_both_runs_by_itself_and_logs_no_content()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(
            Db, [Picks("1")], clock: new FakeTimeProvider(Now),
            services: services => TestHosts.KeepWorkers(services, typeof(TryWorker)));
        await StartAsync(harness, _changed);

        await harness.StartAsync();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while ((await TriesAsync()).Any(t => t.Status != TryStatus.Ok))
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30));
            await Task.Delay(50, Ct);
        }

        await harness.StopAsync();
        Assert.Equal(2, harness.Handler.Requests.Count);
        var log = string.Join('\n', harness.Logs.Lines);
        Assert.DoesNotContain("LLM evaluations", log, StringComparison.Ordinal);
        Assert.DoesNotContain("Picked ", log, StringComparison.Ordinal);
        Assert.DoesNotContain("what was tried", log, StringComparison.Ordinal);
    }
}
