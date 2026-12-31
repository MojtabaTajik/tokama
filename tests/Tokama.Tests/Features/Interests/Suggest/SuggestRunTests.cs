using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Interests;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Features.Interests.PickQuiz;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Interests.Suggest;

/// <summary>Requests from the press to the saved result, through the real worker and provider.</summary>
public sealed class SuggestRunTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private static readonly string _list = InterestsLayout.Write(new(
        "I run.", "",
        [new("Running", [new("Marathon training", "med", "plans")]), new("Home", [new("Kitchen tools", "med", "")])],
        "", "", ""));

    private static DateTimeOffset Now => DigestHarness.Now;

    private DigestWorld? _world;

    /// <summary>
    /// A saved list, a key and a finished quiz of 20 articles. The reader wants them all, so what was left out is
    /// what Tokama got wrong.
    /// </summary>
    private async Task SeedAsync()
    {
        var world = _world = await DigestWorld.CreateAsync(Db);
        await Db.EmptyAsync("schedules"); // or a started host would build a digest
        await world.InterestsAsync(_list, Now.AddHours(-3));
        await QuizSeed.InsertAsync(Db, picked: 12, leftOut: 30, Now.AddDays(-2));
        await using var context = Db.NewContext();
        await QuizStore.StartAsync(context, 0, Now, Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, (bool?)true), Ct);
    }

    private async Task<List<QuizArticle>> ArticlesAsync()
    {
        await using var context = Db.NewContext();
        return await context.QuizArticles.AsNoTracking().OrderBy(a => a.Position).ToListAsync(Ct);
    }

    private async Task<List<InterestSuggestion>> RowsAsync()
    {
        await using var context = Db.NewContext();
        return await context.InterestSuggestions.AsNoTracking().OrderBy(s => s.Id).ToListAsync(Ct);
    }

    private async Task SqlAsync(FormattableString sql)
    {
        await using var context = Db.NewContext();
        await context.Database.ExecuteSqlAsync(sql, Ct);
    }

    private static async Task<TryStart> StartAsync(DigestHarness harness, string form = "typed")
    {
        await using var scope = harness.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SuggestStore>().StartAsync(1, form, Ct);
    }

    // The test host starts only the workers on its own list, so this one is made here.
    private static SuggestWorker Worker(DigestHarness harness) =>
        ActivatorUtilities.CreateInstance<SuggestWorker>(harness.Services);

    private static async Task DrainAsync(DigestHarness harness)
    {
        var passes = 0;
        while (await Worker(harness).RunDueAsync(Ct) > 0)
        {
            Assert.True(++passes < 10);
        }
    }

    /// <summary>One raise, from two articles that were left out.</summary>
    private async Task<StubStep> RaiseAsync()
    {
        var missed = (await ArticlesAsync()).Where(a => !a.Picked).Take(2)
            .Select(a => a.Position.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return DigestHarness.Answer(JsonSerializer.Serialize(new
        {
            suggestions = new[]
            {
                new { change = "raise", topic = "Marathon training", reason = "It left out what you wanted.", articles = missed },
            },
        }));
    }

    [Fact]
    public async Task A_request_sends_the_list_and_the_quiz_with_both_sides_and_stores_the_checked_changes()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);

        Assert.Equal(TryStartKind.Started, (await StartAsync(harness)).Kind);
        await DrainAsync(harness);

        var articles = await ArticlesAsync();
        var row = Assert.Single(await RowsAsync());
        var message = harness.UserMessage(0);
        Assert.Equal(SuggestPrompt.BuildUser(_list, articles, row.Articles), message);

        var from = message.IndexOf("<articles>\n", StringComparison.Ordinal) + "<articles>\n".Length;
        using var sent = JsonDocument.Parse(message[from..message.IndexOf("\n</articles>", StringComparison.Ordinal)]);
        Assert.Equal(20, sent.RootElement.GetArrayLength());
        foreach (var (entry, article) in sent.RootElement.EnumerateArray().Zip(articles))
        {
            // No address, and nothing of a digest but what it did and under which topic of this list.
            Assert.Subset(
                new HashSet<string> { "id", "title", "source", "date", "author", "text", "picked_under", "tokama", "reader" },
                entry.EnumerateObject().Select(p => p.Name).ToHashSet());
            Assert.Equal(article.Picked ? "picked" : "left_out", entry.GetProperty("tokama").GetString());
            Assert.Equal("wanted", entry.GetProperty("reader").GetString());
        }

        Assert.DoesNotContain("https://", message, StringComparison.Ordinal);
        Assert.DoesNotContain("typed", message, StringComparison.Ordinal);
        Assert.DoesNotContain("tools", JsonDocument.Parse(harness.Handler.Requests[0].Body).RootElement
            .EnumerateObject().Select(p => p.Name));

        Assert.Equal((TryStatus.Ok, null, "typed"), (row.Status, row.ErrorKind, row.FormText));
        Assert.True(row is { InputTokens: 1200, OutputTokens: 340, CostUsd: > 0, CalledAt: not null });
        var change = Assert.Single(row.Changes);
        Assert.Equal((ChangeKind.Raise, "Marathon training", "med", "high", false),
            (change.Kind, change.Topic, change.Weight, change.NewWeight, change.Skipped));
        Assert.Equal(2, change.Articles.Count);
    }

    [Fact]
    public async Task The_same_quiz_list_model_and_answers_show_the_stored_result_for_free()
    {
        await SeedAsync();
        var step = await RaiseAsync();
        using var harness = DigestHarness.Create(Db, [step]);
        await StartAsync(harness);
        await DrainAsync(harness);

        Assert.Equal(TryStartKind.Shown, (await StartAsync(harness, "other words")).Kind);
        Assert.Single(await RowsAsync());

        await SqlAsync($"UPDATE pick_quiz_articles SET answer = 0 WHERE position = 1");
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness)).Kind);
    }

    [Fact]
    public async Task The_fifth_call_of_a_day_may_start_and_the_sixth_waits()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.Respond("error-credit-balance")]);
        for (var call = 1; call <= SuggestStore.CallsPerDay; call++)
        {
            // A failed request can be repeated.
            Assert.Equal(TryStartKind.Started, (await StartAsync(harness)).Kind);
            await DrainAsync(harness);
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        var sixth = await StartAsync(harness);

        Assert.Equal((TryStartKind.LimitReached, Now.AddHours(24)), (sixth.Kind, sixth.FreeAt));
        Assert.All(await RowsAsync(), r => Assert.Equal(AiErrorKinds.AiQuotaExhausted, r.ErrorKind));
        Assert.Equal(SuggestStore.CallsPerDay, harness.Handler.Requests.Count);
        harness.Clock.Advance(Now.AddHours(24) - harness.Clock.GetUtcNow());
        Assert.Equal(TryStartKind.Started, (await StartAsync(harness)).Kind);
    }

    [Fact]
    public async Task A_request_that_was_under_way_at_a_restart_is_never_made_again()
    {
        await SeedAsync();
        using (var first = DigestHarness.Create(Db, [StubStep.HangUntilCancelled()]))
        {
            await StartAsync(first);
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

        Assert.NotNull((await RowsAsync())[0].CalledAt);
        using var second = DigestHarness.Create(Db, [await RaiseAsync()]);
        await DrainAsync(second);

        Assert.Empty(second.Handler.Requests);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((TryStatus.Failed, AiErrorKinds.Abandoned), (row.Status, row.ErrorKind));
    }

    [Fact]
    public async Task A_request_that_was_claimed_but_not_called_at_a_restart_is_made_once()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);
        await StartAsync(harness);
        await SqlAsync($"UPDATE interest_suggestions SET locked_until = {long.MaxValue}");

        await DrainAsync(harness);

        Assert.Single(harness.Handler.Requests);
        Assert.Equal(TryStatus.Ok, Assert.Single(await RowsAsync()).Status);
    }

    [Fact]
    public async Task A_called_request_whose_lease_ran_out_is_neither_claimed_nor_marked_again()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);
        await StartAsync(harness);
        await SqlAsync($"UPDATE interest_suggestions SET locked_until = 1, called_at = 1");

        // The claim itself refuses it, before anything ends it.
        var claimer = harness.Services.GetRequiredService<WorkClaimer>();
        Assert.Empty(await claimer.ClaimAsync(SuggestWorker.Claim, 1, SuggestWorker.Lease, Ct));
        await using (var scope = harness.Services.CreateAsyncScope())
        {
            var row = (await RowsAsync())[0];
            var store = scope.ServiceProvider.GetRequiredService<SuggestStore>();
            Assert.False(await store.MarkCalledAsync(new WorkClaim(row.Id, row.LockedUntil!.Value), Ct));
        }

        await DrainAsync(harness);

        Assert.Empty(harness.Handler.Requests);
        Assert.Equal(AiErrorKinds.Abandoned, Assert.Single(await RowsAsync()).ErrorKind);
    }

    public static TheoryData<string, string> NoCall() => new()
    {
        { "DELETE FROM api_keys", AiErrorKinds.NoKey },
        { "UPDATE api_keys SET model = 'another'", AiErrorKinds.ModelUnavailable },
        { "DELETE FROM pick_quiz_articles", "internal_error" },
    };

    [Theory]
    [MemberData(nameof(NoCall))]
    public async Task A_request_that_cannot_be_made_fails_without_a_call(string change, string error)
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);
        await StartAsync(harness);
        await using (var context = Db.NewContext())
        {
            await context.Database.ExecuteSqlRawAsync(change, Ct);
        }

        await DrainAsync(harness);

        Assert.Empty(harness.Handler.Requests);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((TryStatus.Failed, error, null), (row.Status, row.ErrorKind, row.CalledAt));
    }

    [Fact]
    public async Task A_refused_key_is_marked_and_an_unreadable_answer_still_costs()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer("No."), StubStep.Respond("error-invalid-key")]);
        await StartAsync(harness);
        await DrainAsync(harness);
        await StartAsync(harness);
        await DrainAsync(harness);

        var rows = await RowsAsync();
        Assert.Equal((AiErrorKinds.BadModelAnswer, true), (rows[0].ErrorKind, rows[0].CostUsd > 0));
        Assert.Equal(AiErrorKinds.KeyInvalid, rows[1].ErrorKind);
        await using var context = Db.NewContext();
        Assert.Equal(ApiKeyStatus.Invalid, (await context.ApiKeys.SingleAsync(Ct)).Status);
        Assert.Equal((TryStartKind.NoKey, AiErrorKinds.KeyInvalid),
            ((await StartAsync(harness)).Kind, (await StartAsync(harness)).ErrorKind));
    }

    [Fact]
    public async Task A_request_and_a_try_do_not_run_together_and_a_new_quiz_waits()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);
        await StartAsync(harness);

        Assert.Equal(TryStartKind.UnderWay, (await StartAsync(harness)).Kind);
        await using (var scope = harness.Services.CreateAsyncScope())
        {
            var tries = scope.ServiceProvider.GetRequiredService<TryStore>();
            Assert.Equal(TryStartKind.Suggesting, (await tries.StartAsync(1, _list + "x", Ct)).Kind);
        }

        await using (var context = Db.NewContext())
        {
            Assert.False((await QuizStore.StateAsync(context, Now.AddDays(31), Ct)).CanStart);
        }
    }

    [Fact]
    public async Task A_new_quiz_forgets_the_text_of_the_one_before_and_keeps_its_cost()
    {
        await SeedAsync();
        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);
        await StartAsync(harness);
        await DrainAsync(harness);
        var cost = (await RowsAsync())[0].CostUsd;

        await QuizSeed.InsertAsync(Db, picked: 12, leftOut: 30, Now.AddDays(29), "later ");
        await using (var context = Db.NewContext())
        {
            await QuizStore.StartAsync(context, 1, Now.AddDays(31), Ct);
        }

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(("", "", cost), (row.ListText, row.FormText, row.CostUsd));
        Assert.Empty(row.Articles);
        Assert.Empty(row.Changes);
        Assert.NotNull(row.ClosedAt);
    }

    [Theory]
    [InlineData("saved after the check")]
    [InlineData("nothing wrong")]
    [InlineData("a list the form can't open")]
    public async Task A_press_that_has_no_offer_writes_nothing(string why)
    {
        await SeedAsync();
        switch (why)
        {
            case "saved after the check":
                await _world!.InterestsAsync(_list, Now.AddMinutes(1));
                break;
            case "nothing wrong":
                await SqlAsync($"UPDATE pick_quiz_articles SET answer = picked");
                break;
            default:
                await _world!.InterestsAsync("## Mine\n- [high] Tides\n", Now.AddHours(-1));
                break;
        }

        using var harness = DigestHarness.Create(Db, [await RaiseAsync()]);

        Assert.Equal(TryStartKind.Unavailable, (await StartAsync(harness)).Kind);
        Assert.Empty(await RowsAsync());
    }
}
