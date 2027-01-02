using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Digests;
using Tokama.Features.Digests.Ranking;
using Tokama.Features.Digests.Run;
using Tokama.Features.Digests.Validation;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;
using static Tokama.Tests.Features.Digests.DigestAnswers;
using static Tokama.Tests.Features.Digests.DigestHarness;

namespace Tokama.Tests.Features.Digests;

/// <summary>One run from claim to saved rows: what is sent, what is stored, and how each failure ends.</summary>
public sealed class DigestRunTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private static string Good => Json(Pick("1"), Pick("2"));

    private static string OneGoodOneBad => Json(Pick("1"), Pick("2", Unsupported));

    private static AiModel Sonnet(DigestHarness harness) =>
        harness.Services.GetRequiredService<AiRegistry>().Find("anthropic")!.Models.Single(m => m.Id == DigestWorld.Model);

    private async Task<(DigestWorld World, long[] Items)> WorldAsync()
    {
        var world = await DigestWorld.CreateAsync(Db);
        return (world, await world.FourItemsAsync());
    }

    private static async Task AssertAdvancedAsync(DigestWorld world)
    {
        var schedule = await world.ScheduleAsync();
        Assert.Null(schedule.LockedUntil);
        Assert.Equal(DigestHarness.Now.AddDays(1), schedule.NextDueAt);
    }

    [Fact]
    public async Task A_due_schedule_becomes_a_saved_digest_and_the_request_holds_no_link()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var alpha = await world.ItemAsync(world.FeedA, "alpha", hoursAgo: 1, author: "Ann", canonicalUrl: "https://site-alpha.test/canonical");
        var beta = await world.ItemAsync(world.FeedB, "beta", hoursAgo: 2, text: Text("beta") + " See https://example.org/x for more.");
        var answer = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["headline"] = "Models were measured",
            ["picks"] = new[] { Pick("1") },
            ["scores"] = new Dictionary<string, object> { ["1"] = 5, ["2"] = 9 },
        });
        using var harness = DigestHarness.Create(Db, [Answer(answer, cacheRead: 700, cacheWrite: 300)]);

        Assert.Equal(1, await harness.RunAsync());

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, DigestTrigger.Schedule, null), (digest.Status, digest.Trigger, digest.ErrorKind));
        Assert.Equal(("anthropic", DigestWorld.Model, "Models were measured"), (digest.Provider, digest.Model, digest.Headline));
        Assert.Equal((1200, 340, 700, 300), (digest.InputTokens, digest.OutputTokens, digest.CacheReadTokens, digest.CacheWriteTokens));
        Assert.Equal(AiCost.Calculate(Sonnet(harness), new AiUsage(1200, 340, 700, 300)), digest.CostUsd);
        Assert.Equal((2, 2, 0, 1500), (digest.ItemsInWindow, digest.ItemsConsidered, digest.ItemsDropped, digest.ExcerptChars));
        Assert.Equal((DigestHarness.Now, DigestHarness.Now.AddHours(-26), DigestHarness.Now), (digest.StartedAt, digest.WindowStart, digest.WindowEnd));
        Assert.Equal(DigestHarness.Now, digest.FinishedAt);
        Assert.Equal([new DigestTab("ai", "AI"), new DigestTab("security", "Security")], digest.Tabs);

        var pick = Assert.Single(await world.PicksAsync(digest.Id));
        Assert.Equal((alpha, (short)1, "ai", Topic, PickWeight.High), (pick.ItemId, pick.Rank, pick.Tab, pick.Rule, pick.Weight));
        Assert.Equal(("Summary of item 1.", "Why item 1 matters.", false, false), (pick.Summary, pick.Why, pick.IsUrgent, pick.IsUpdate));
        Assert.Equal([Quote], pick.Evidence);
        Assert.Equal(
            ("The alpha benchmark results", "Feed A of reader", "https://site-alpha.test/alpha", "Ann", DigestHarness.Now.AddHours(-2)),
            (pick.Title, pick.SourceTitle, pick.Url, pick.Author, pick.PublishedAt));
        Assert.Equal(
            new (long, short?)[] { (alpha, 5), (beta, null) },
            (await world.ItemsAsync(digest.Id)).Select(i => (i.ItemId, i.Score)));
        await AssertAdvancedAsync(world);

        var request = Assert.Single(harness.Handler.Requests);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal(DigestWorld.Model, body.RootElement.GetProperty("model").GetString());
        Assert.Equal(16_000, body.RootElement.GetProperty("max_tokens").GetInt32());
        var system = body.RootElement.GetProperty("system")[0];
        Assert.Equal("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal(DigestPrompt.System, system.GetProperty("text").GetString());
        Assert.False(body.RootElement.TryGetProperty("tools", out _));

        var message = harness.UserMessage(0);
        Assert.Contains("<today>2026-12-21</today>", message, StringComparison.Ordinal);
        Assert.Contains("See https://example.org/x for more.", message, StringComparison.Ordinal);
        Assert.All(
            new[] { "site-alpha.test", "site-beta.test", "a.reader.test", "b.reader.test", DigestWorld.ApiKey },
            host => Assert.DoesNotContain(host, message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_cut_off_after_an_answered_call_keeps_what_that_call_cost()
    {
        var (world, _) = await WorldAsync();
        using var shutdown = new CancellationTokenSource();
        var cutOff = StubStep.HangUntilCancelled() with { Before = shutdown.CancelAsync };
        var first = Answer(OneGoodOneBad, inputTokens: 1100, outputTokens: 220, cacheRead: 30, cacheWrite: 40);
        using var harness = DigestHarness.Create(Db, [first, cutOff, Answer(Good)]);
        var runner = harness.Services.GetRequiredService<DigestRunner>();

        await runner.RunDueAsync(shutdown.Token);
        harness.Clock.Advance(TimeSpan.FromMinutes(21));
        await harness.RunAsync();

        var digest = (await world.DigestsAsync())[0];
        Assert.Equal((DigestStatus.Failed, AiErrorKinds.Abandoned), (digest.Status, digest.ErrorKind));
        Assert.Equal(
            (1100, 220, 30, 40), (digest.InputTokens, digest.OutputTokens, digest.CacheReadTokens, digest.CacheWriteTokens));
        Assert.Equal(AiCost.Calculate(Sonnet(harness), new AiUsage(1100, 220, 30, 40)), digest.CostUsd);
    }

    /// <summary>
    /// Haiku has a price for long prompts and is not enabled yet, so this run gets a registry that enables it.
    /// </summary>
    [Fact]
    public async Task A_cut_off_run_keeps_the_sum_of_its_answered_calls_each_at_its_own_price()
    {
        const string haiku = "claude-haiku-5-5";
        var (world, _) = await WorldAsync();
        await world.SqlAsync($"UPDATE api_keys SET model = {haiku}");
        using var shutdown = new CancellationTokenSource();
        var longPrompt = Answer(OneGoodOneBad, inputTokens: 150_000, outputTokens: 220, cacheRead: 1000, cacheWrite: 2000);
        var shortPrompt = Answer(OneGoodOneBad, inputTokens: 1200, outputTokens: 340, cacheRead: 500, cacheWrite: 800);
        var cutOff = StubStep.HangUntilCancelled() with { Before = shutdown.CancelAsync };
        using var harness = DigestHarness.Create(
            Db, [longPrompt, shortPrompt, cutOff, Answer(Good)],
            services: s => s.AddSingleton(sp => new AiRegistry(
                new EveryModelEnabled(sp), sp.GetServices<AiProviderRegistration>(),
                sp.GetRequiredService<IOptionsMonitor<AiProviderOptions>>())));
        var runner = harness.Services.GetRequiredService<DigestRunner>();

        await runner.RunDueAsync(shutdown.Token);
        harness.Clock.Advance(TimeSpan.FromMinutes(21));
        await harness.RunAsync();

        var digest = (await world.DigestsAsync())[0];
        Assert.Equal(AiErrorKinds.Abandoned, digest.ErrorKind);
        Assert.Equal(
            (151_200, 560, 1500, 2800),
            (digest.InputTokens, digest.OutputTokens, digest.CacheReadTokens, digest.CacheWriteTokens));
        var model = harness.Services.GetRequiredService<AiRegistry>().Find("anthropic")!.Models.Single(m => m.Id == haiku);
        Assert.Equal(
            AiCost.Calculate(model, new AiUsage(150_000, 220, 1000, 2000)) + AiCost.Calculate(model, new AiUsage(1200, 340, 500, 800)),
            digest.CostUsd);
    }

    private sealed class EveryModelEnabled(IServiceProvider services) : IServiceProvider
    {
        public object? GetService(Type serviceType) => new Enabled((IAiProvider)services.GetRequiredService(serviceType));

        private sealed class Enabled(IAiProvider inner) : IAiProvider
        {
            public string Id => inner.Id;


            public IReadOnlyList<AiModel> Models => [.. inner.Models.Select(m => m with { Enabled = true })];

            public Task<KeyCheck> CheckKeyAsync(string apiKey, string modelId, CancellationToken ct) =>
                inner.CheckKeyAsync(apiKey, modelId, ct);

            public Task<AiResult> CompleteAsync(AiRequest request, string apiKey, CancellationToken ct) =>
                inner.CompleteAsync(request, apiKey, ct);
        }
    }

    [Fact]
    public async Task A_row_that_another_claim_marked_abandoned_is_not_written_again()
    {
        var (world, _) = await WorldAsync();
        var taken = Answer(Good) with
        {
            Before = async () =>
            {
                await world.EditScheduleAsync(s => s.LockedUntil += TimeSpan.FromSeconds(1));
                await world.SqlAsync($"UPDATE digests SET status = 'failed', error_kind = 'abandoned'");
            },
        };
        using var harness = DigestHarness.Create(Db, [taken]);

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Failed, 0, 0m), (digest.Status, digest.InputTokens, digest.CostUsd));
    }

    [Fact]
    public async Task A_rejected_pick_is_repaired_and_both_rounds_are_paid_and_recorded()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [Answer(OneGoodOneBad), Answer(Good, inputTokens: 2000, outputTokens: 500)]);

        await harness.RunAsync();

        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.Contains("<previous_picks>\n{", harness.UserMessage(1), StringComparison.Ordinal);
        Assert.Contains("REJECTED: evidence quote not found", harness.UserMessage(1), StringComparison.Ordinal);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, 3200, 840), (digest.Status, digest.InputTokens, digest.OutputTokens));
        Assert.Equal(
            AiCost.Calculate(Sonnet(harness), new AiUsage(1200, 340, 0, 0))
                + AiCost.Calculate(Sonnet(harness), new AiUsage(2000, 500, 0, 0)),
            digest.CostUsd);
        Assert.Equal(2, (await world.PicksAsync(digest.Id)).Count);
        var rejection = Assert.Single(await world.RejectionsAsync(digest.Id));
        Assert.Equal(((short)0, RejectionKinds.QuoteNotFound, 1), (rejection.Round, rejection.Kind, rejection.Count));
    }

    // Merging before the repair rounds would make a good repaired answer look like one with fewer picks.
    [Fact]
    public async Task Picks_of_one_story_are_saved_as_one_after_the_repair_rounds()
    {
        var (world, items) = await WorldAsync();
        using var harness = DigestHarness.Create(Db,
        [
            Answer(Json(Pick("1"), Pick("2"), Pick("3", Unsupported))),
            Answer(WithStories([["1", "2", "3", "4"]], Pick("1"), Pick("2"), Pick("3"))),
        ]);

        await harness.RunAsync();

        var picks = await world.PicksAsync((await world.DigestAsync()).Id);
        var pick = Assert.Single(picks);
        Assert.Equal((items[0], (short)1), (pick.ItemId!.Value, pick.Rank));
        // Also "gamma", of the pick's own source, and "delta", a second one of a source: a wrong group stays visible.
        Assert.Equal(
            ["https://site-beta.test/beta", "https://site-gamma.test/gamma", "https://site-delta.test/delta"],
            pick.AlsoCovered.Select(l => l.Url));
        Assert.Equal(4, (await world.ItemsAsync(pick.DigestId)).Count);
    }

    // Of the copies that code found for an article of the group, only a source that the group does not name is added.
    [Fact]
    public async Task The_copies_of_another_article_of_a_story_add_only_new_sources()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var third = await world.FeedAsync("Feed C of reader", "https://c.test/rss");
        const string other = "Another report on the same benchmark";
        await world.ItemAsync(world.FeedA, "lead", hoursAgo: 1);
        await world.ItemAsync(world.FeedB, "member", hoursAgo: 2, title: other);
        await world.ItemAsync(world.FeedA, "ofA", hoursAgo: 3, title: other);
        await world.ItemAsync(world.FeedB, "ofB", hoursAgo: 4, title: other);
        await world.ItemAsync(third, "ofC", hoursAgo: 5, title: other);
        using var harness = DigestHarness.Create(Db, [Answer(WithStories([["1", "2"]], Pick("1")))]);

        await harness.RunAsync();

        var pick = Assert.Single(await world.PicksAsync((await world.DigestAsync()).Id));
        Assert.Equal(["https://site-member.test/member", "https://site-ofC.test/ofC"], pick.AlsoCovered.Select(l => l.Url));
    }

    // No item names Kubernetes or PostgreSQL: two such picks take the places, and neither a third nor an exceptional
    // one after them is worth a call. A pick refused for anything else still is, and the round after it stops again.
    [Theory]
    [InlineData(null, 1, 2)]
    [InlineData("exceptional", 1, 2)]
    [InlineData("bad quote", 2, 3)]
    public async Task A_repair_is_not_asked_for_picks_that_only_found_both_places_taken(string? fourth, int requests, int saved)
    {
        var (world, _) = await WorldAsync();
        const string stack = "Exploited vulnerabilities that affect Kubernetes";
        Dictionary<string, object>[] outside = [Pick("1", rule: stack), Pick("2", rule: stack), Pick("3", rule: stack)];
        using var harness = DigestHarness.Create(Db, fourth switch
        {
            "bad quote" => [Answer(Json([.. outside, Pick("4", Unsupported)])), Answer(Json([.. outside, Pick("4")]))],
            "exceptional" => [Answer(Json([.. outside, Pick("4", rule: PickValidator.Exceptional)]))],
            _ => [Answer(Json(outside))],
        });

        await harness.RunAsync();

        Assert.Equal(requests, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal(saved, (await world.PicksAsync(digest.Id)).Count);
        Assert.Contains(await world.RejectionsAsync(digest.Id), r => r.Kind == RejectionKinds.NoStackMatch);
    }

    [Fact]
    public async Task After_two_failing_repair_rounds_only_the_checked_picks_are_saved()
    {
        var (world, items) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [Answer(OneGoodOneBad)]);

        await harness.RunAsync();

        Assert.Equal(3, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal(DigestStatus.Ok, digest.Status);
        Assert.Equal(items[0], Assert.Single(await world.PicksAsync(digest.Id)).ItemId);
        Assert.Equal(new short[] { 0, 1, 2 }, (await world.RejectionsAsync(digest.Id)).Select(r => r.Round));
    }

    [Fact]
    public async Task A_repair_with_fewer_picks_is_not_adopted_but_its_rejections_are_recorded()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(
            Db, [Answer(Json(Pick("1"), Pick("2"), Pick("3", Unsupported))), Answer(Json(Pick("1"), Pick("3", Unsupported)))]);

        await harness.RunAsync();

        Assert.Equal(2, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal(2, (await world.PicksAsync(digest.Id)).Count);
        Assert.Equal(new short[] { 0, 1 }, (await world.RejectionsAsync(digest.Id)).Select(r => r.Round));
    }

    [Theory]
    [InlineData("complete-max-tokens", AiErrorKinds.AnswerTruncated, 16_000)]
    [InlineData("complete-refusal", AiErrorKinds.AiRefused, null)]
    [InlineData("error-billing", AiErrorKinds.AiQuotaExhausted, 0)]
    [InlineData("error-permission-denied", AiErrorKinds.AiPermissionDenied, 0)]
    [InlineData("error-bad-request", AiErrorKinds.AiError, 0)]
    [InlineData("network", AiErrorKinds.AiError, 0)]
    public async Task A_failed_first_round_is_not_retried_and_advances_the_schedule(string step, string error, int? outputTokens)
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [step == "network" ? StubStep.NetworkFailure() : StubStep.Respond(step)]);

        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Failed, error), (digest.Status, digest.ErrorKind));
        if (outputTokens is { } expected)
        {
            Assert.Equal(expected, digest.OutputTokens);
        }

        Assert.Empty(await world.PicksAsync(digest.Id));
        Assert.Equal(ApiKeyStatus.Valid, (await ApiKeyRows.ReadAsync(Db))!.Status);
        await AssertAdvancedAsync(world);
    }

    [Fact]
    public async Task An_answer_that_is_no_picks_object_fails_and_is_still_paid_for()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [Answer("not json")]);

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Failed, AiErrorKinds.BadModelAnswer), (digest.Status, digest.ErrorKind));
        Assert.True(digest.CostUsd > 0);
        Assert.Equal(4, digest.ItemsConsidered);
        Assert.Empty(await world.ItemsAsync(digest.Id));
        await AssertAdvancedAsync(world);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_key_is_marked_and_in_a_repair_round_the_picks_are_kept(bool inRepair)
    {
        var (world, _) = await WorldAsync();
        var refused = StubStep.Respond("error-invalid-key");
        using var harness = DigestHarness.Create(Db, inRepair ? [Answer(OneGoodOneBad), refused] : [refused]);

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal(
            inRepair ? (DigestStatus.Ok, null) : (DigestStatus.Failed, AiErrorKinds.KeyInvalid),
            (digest.Status, digest.ErrorKind));
        Assert.Equal(inRepair ? 1 : 0, (await world.PicksAsync(digest.Id)).Count);
        var row = await ApiKeyRows.ReadAsync(Db);
        Assert.Equal((ApiKeyStatus.Invalid, ApiKeyInvalidReason.Refused), (row!.Status, row.InvalidReason));
    }

    [Fact]
    public async Task A_window_too_long_for_the_model_is_sent_once_more_with_half_the_items()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.Respond("error-context-too-long"), Answer(Json(Pick("1")))]);

        await harness.RunAsync();

        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.Contains("gamma", harness.UserMessage(0), StringComparison.Ordinal);
        // Fair share of the two feeds: the newest of each stays.
        Assert.DoesNotContain("gamma", harness.UserMessage(1), StringComparison.Ordinal);
        Assert.Contains("beta", harness.UserMessage(1), StringComparison.Ordinal);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, 4, 2, 2), (digest.Status, digest.ItemsInWindow, digest.ItemsConsidered, digest.ItemsDropped));
        Assert.Equal(2, (await world.ItemsAsync(digest.Id)).Count);
    }

    [Fact]
    public async Task A_window_that_stays_too_long_fails_after_two_requests()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.Respond("error-context-too-long")]);

        await harness.RunAsync();

        Assert.Equal(2, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Failed, DigestErrorKinds.WindowTooLarge), (digest.Status, digest.ErrorKind));
        await AssertAdvancedAsync(world);
    }

    [Fact]
    public async Task A_model_that_finds_the_prompt_too_long_gets_it_without_the_feedback_before_without_items()
    {
        var (world, _) = await WorldAsync();
        var earlier = await world.EarlierDigestAsync(
            DigestHarness.Now.AddDays(-9),
            picks:
            [
                new Pick { Title = "Wanted", Summary = "Said much", PublishedAt = DigestHarness.Now.AddDays(-9) },
                new Pick { Title = "Disliked", Summary = "Said little", PublishedAt = DigestHarness.Now.AddDays(-9) },
            ]);
        await world.SqlAsync(
            $"INSERT INTO pick_states (pick_id, rating, reason, rated_at) SELECT id, CASE title WHEN 'Wanted' THEN 'worth_it' ELSE 'not_interested' END, CASE title WHEN 'Wanted' THEN NULL ELSE 'shallow' END, {DigestHarness.Now.AddDays(-1)} FROM picks WHERE digest_id = {earlier}");
        var tooLong = StubStep.Respond("error-context-too-long");
        using var harness = DigestHarness.Create(Db, [tooLong, tooLong, tooLong, Answer(Json(Pick("1")))]);

        await harness.RunAsync();

        var sent = Enumerable.Range(0, harness.Handler.Requests.Count).Select(harness.UserMessage).ToList();
        Assert.Equal(
            [(true, true, true), (false, true, true), (false, false, true), (false, false, false)],
            sent.Select(m => (
                m.Contains("Said much", StringComparison.Ordinal),
                m.Contains("Said little", StringComparison.Ordinal),
                m.Contains("gamma", StringComparison.Ordinal))));
        Assert.Contains("Disliked", sent[3], StringComparison.Ordinal);
        Assert.Equal(DigestStatus.Ok, (await world.DigestAsync()).Status);
    }

    // Each emoji is 14 characters as it is sent. A reader has 400 items: with emoji titles and texts they are about
    // 5,000,000, and half of them are still over the limit of 2,000,000. With plain titles, 3,500,000 and half fits.
    [Theory]
    [InlineData(true, 0, 200)]
    [InlineData(false, 1, 200)]
    public async Task A_prompt_that_is_too_large_as_sent_is_not_sent(bool emojiTitles, int requests, int considered)
    {
        var world = await DigestWorld.CreateAsync(Db);
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 700));
        await ManyItemsAsync(world, i => emojiTitles ? $"n{i} {emoji[..600]}" : $"The benchmark results number {i}", emoji);
        using var harness = DigestHarness.Create(Db, [Answer(Json())], _manyPerFeed);

        await harness.RunAsync();

        Assert.Equal(requests, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal(considered, digest.ItemsConsidered);
        Assert.Equal(
            requests == 0 ? (DigestStatus.Failed, DigestErrorKinds.WindowTooLarge) : (DigestStatus.Ok, null),
            (digest.Status, digest.ErrorKind));
    }

    [Fact]
    public async Task A_full_window_in_a_script_outside_ASCII_is_sent_whole_in_one_request()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var text = string.Concat(Enumerable.Repeat("\u067e\u0698\u0648\u0647\u0634 ", 200));
        await ManyItemsAsync(world, i => $"{i} {text[..60]}", text);
        using var harness = DigestHarness.Create(Db, [Answer(Json())], _manyPerFeed);

        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        Assert.Equal((DigestStatus.Ok, 400), ((await world.DigestAsync()).Status, (await world.DigestAsync()).ItemsConsidered));
    }

    [Fact]
    public async Task A_repair_round_that_is_too_large_as_sent_is_not_sent_and_the_first_picks_stay()
    {
        var (world, _) = await WorldAsync();
        var rejected = Pick("2", Unsupported);
        rejected["why"] = new string('\u00e9', 400_000); // the previous answer goes into the repair message
        // Json writes é as six plain characters. Unescaped, the answer is 400,000 characters, far under the limit as
        // text and over it only as it is sent.
        var answer = Json(Pick("1"), rejected).Replace("\\u00E9", "\u00e9", StringComparison.Ordinal);
        using var harness = DigestHarness.Create(Db, [Answer(answer), Answer(Good)]);

        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        var digest = await world.DigestAsync();
        Assert.Equal(DigestStatus.Ok, digest.Status);
        Assert.Single(await world.PicksAsync(digest.Id));
    }

    /// <summary>Lets the two feeds of a world fill a window of 400 items.</summary>
    private static readonly Dictionary<string, string?> _manyPerFeed = new() { ["Digests:Caps:MaxPerFeed"] = "400" };

    private async Task ManyItemsAsync(DigestWorld world, Func<int, string> title, string text)
    {
        await using var context = Db.NewContext();
        context.Items.AddRange(Enumerable.Range(0, 400).Select(i => new Item
        {
            FeedId = i % 2 == 0 ? world.FeedA : world.FeedB,
            Guid = $"many-{i}",
            Url = $"https://many.example.test/{i}",
            Title = title(i),
            Text = text,
            PublishedAt = DigestHarness.Now.AddHours(-2),
            FirstSeenAt = DigestHarness.Now.AddHours(-1),
            ContentHash = [1],
        }));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("error-rate-limited", 7)]
    [InlineData("error-overloaded", 5)]
    [InlineData("error-server", 5)]
    public async Task A_transient_failure_is_retried_once_after_its_wait(string failure, int waitSeconds)
    {
        var (world, _) = await WorldAsync();
        var sentAt = new List<DateTimeOffset>();
        var clock = new FakeTimeProvider(DigestHarness.Now);
        Task Stamp()
        {
            sentAt.Add(clock.GetUtcNow());
            return Task.CompletedTask;
        }

        using var harness = DigestHarness.Create(
            Db, [StubStep.Respond(failure) with { Before = Stamp }, Answer(Good) with { Before = Stamp }], clock: clock);

        await RunWithClockAsync(harness, TimeSpan.FromSeconds(1), () => harness.Handler.Requests.Count == 1);

        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.True(sentAt[1] - sentAt[0] >= TimeSpan.FromSeconds(waitSeconds));
        Assert.Equal(DigestStatus.Ok, (await world.DigestAsync()).Status);
    }

    [Theory]
    [InlineData("error-overloaded", AiErrorKinds.AiOverloaded)]
    [InlineData("error-server", AiErrorKinds.AiError)]
    public async Task A_failure_that_persists_past_the_one_retry_fails_the_run(string failure, string error)
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.Respond(failure)]);

        await RunWithClockAsync(harness, TimeSpan.FromSeconds(1), () => harness.Handler.Requests.Count == 1);

        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.Equal(error, (await world.DigestAsync()).ErrorKind);
    }

    [Fact]
    public async Task The_first_call_is_sent_even_when_less_than_a_full_timeout_is_left()
    {
        var (world, _) = await WorldAsync();
        var clock = new FakeTimeProvider(DigestHarness.Now);
        // The longest allowed timeout, and 6 minutes gone before the second request of the halving rebuild.
        var tooLong = StubStep.Respond("error-context-too-long") with
        {
            Before = () =>
            {
                clock.Advance(TimeSpan.FromMinutes(6));
                return Task.CompletedTask;
            },
        };
        using var harness = DigestHarness.Create(Db, [tooLong, Answer(Good)], clock: clock);

        await harness.RunAsync();

        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.Equal(DigestStatus.Ok, (await world.DigestAsync()).Status);
    }

    [Theory]
    [InlineData("3600", AiErrorKinds.AiRateLimited)]
    [InlineData("61", AiErrorKinds.AiRateLimited)]
    public async Task A_long_retry_after_fails_at_once(string retryAfter, string error)
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [RateLimited(retryAfter)]);

        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        Assert.Equal(error, (await world.DigestAsync()).ErrorKind);
        Assert.Equal(DigestHarness.Now, harness.Clock.GetUtcNow());
    }

    [Fact]
    public async Task A_run_retries_only_once_even_across_its_rounds()
    {
        var (world, _) = await WorldAsync();
        var limited = StubStep.Respond("error-rate-limited");
        using var harness = DigestHarness.Create(Db, [limited, Answer(OneGoodOneBad), limited]);

        await RunWithClockAsync(harness, TimeSpan.FromSeconds(1), () => harness.Handler.Requests.Count == 1);

        Assert.Equal(3, harness.Handler.Requests.Count);
        var digest = await world.DigestAsync();
        Assert.Equal(DigestStatus.Ok, digest.Status);
        Assert.Single(await world.PicksAsync(digest.Id));
        Assert.Contains(harness.Logs.Lines, line => line.Contains("repair stopped", StringComparison.Ordinal)
            && line.EndsWith("round 1: ai_rate_limited ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_run_budget_ends_a_call_that_does_not_answer()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.HangUntilCancelled()]);

        await RunWithClockAsync(harness, TimeSpan.FromMinutes(1), () => harness.Handler.Requests.Count == 1);

        Assert.Single(harness.Handler.Requests);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Failed, AiErrorKinds.Timeout), (digest.Status, digest.ErrorKind));
        Assert.True(digest.FinishedAt - digest.StartedAt >= TimeSpan.FromMinutes(15));
        Assert.Null((await world.ScheduleAsync()).LockedUntil);
    }

    [Theory]
    [InlineData(6, 1)] // 9 minutes are left, less than one provider timeout of 10
    [InlineData(4, 3)]
    public async Task A_repair_round_needs_a_full_provider_timeout_left(int firstCallMinutes, int requests)
    {
        var (world, _) = await WorldAsync();
        var clock = new FakeTimeProvider(DigestHarness.Now);
        var slow = Answer(OneGoodOneBad) with
        {
            Before = () =>
            {
                clock.Advance(TimeSpan.FromMinutes(firstCallMinutes));
                return Task.CompletedTask;
            },
        };
        using var harness = DigestHarness.Create(Db, [slow, Answer(OneGoodOneBad)], clock: clock);

        await harness.RunAsync();

        Assert.Equal(requests, harness.Handler.Requests.Count);
        Assert.Equal(DigestStatus.Ok, (await world.DigestAsync()).Status);
    }

    [Theory]
    [InlineData(null, AiErrorKinds.NoKey, DigestStatus.Skipped)]
    [InlineData("unreadable", AiErrorKinds.KeyUnreadable, DigestStatus.Failed)]
    [InlineData("model", AiErrorKinds.ModelUnavailable, DigestStatus.Failed)]
    public async Task A_key_that_cannot_be_used_ends_the_run_before_any_request(string? fault, string error, DigestStatus status)
    {
        var world = await DigestWorld.CreateAsync(Db, key: fault is not null);
        await world.FourItemsAsync();
        switch (fault)
        {
            case "unreadable": // the last byte of the tag
                await using (var context = Db.NewContext())
                {
                    var stored = await context.ApiKeys.SingleAsync(Ct);
                    stored.Ciphertext = [.. stored.Ciphertext[..^1], (byte)(stored.Ciphertext[^1] ^ 1)];
                    await context.SaveChangesAsync(Ct);
                }

                break;
            case "model":
                await world.SqlAsync($"UPDATE api_keys SET model = 'claude-haiku-5-5'");
                break;
        }

        using var harness = DigestHarness.Create(Db, [Answer(Good)]);

        await harness.RunAsync();

        Assert.Empty(harness.Handler.Requests);
        var digest = await world.DigestAsync();
        Assert.Equal((status, error, DigestHarness.Now), (digest.Status, digest.ErrorKind, digest.FinishedAt));
        var row = await ApiKeyRows.ReadAsync(Db);
        Assert.Equal(fault == "unreadable" ? ApiKeyStatus.Invalid : fault is null ? null : ApiKeyStatus.Valid, row?.Status);
        await AssertAdvancedAsync(world);
    }

    [Theory]
    [InlineData("interests", DigestErrorKinds.NoInterests)]
    [InlineData("topics", DigestErrorKinds.NoInterests)]
    [InlineData("feeds", DigestErrorKinds.NoFeeds)]
    [InlineData("items", DigestErrorKinds.NoNewItems)]
    [InlineData("backlog", DigestErrorKinds.NoNewItems)]
    public async Task A_run_with_nothing_to_rank_is_skipped_without_a_request(string missing, string error)
    {
        var world = await DigestWorld.CreateAsync(Db, interests: missing is not ("interests" or "topics"), feeds: missing != "feeds");
        if (missing == "topics")
        {
            await world.InterestsAsync("I like nice things.", DigestHarness.Now);
        }

        if (missing is "interests" or "topics")
        {
            await world.FourItemsAsync();
        }

        if (missing == "items")
        {
            await world.ItemAsync(world.FeedA, "old", hoursAgo: 27);
        }

        if (missing == "backlog")
        {
            await world.ItemAsync(world.FeedA, "backlog", hoursAgo: 1, age: TimeSpan.FromDays(30));
        }

        using var harness = DigestHarness.Create(Db, [Answer(Good)]);

        await harness.RunAsync();

        Assert.Empty(harness.Handler.Requests);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Skipped, error, DigestHarness.Now), (digest.Status, digest.ErrorKind, digest.FinishedAt));
        await AssertAdvancedAsync(world);
    }

    [Fact]
    public async Task A_reader_who_has_not_finished_setup_keeps_only_the_newest_setup_skip()
    {
        var world = await DigestWorld.CreateAsync(Db, key: false);
        var checkedRow = await world.EarlierDigestAsync(
            DigestHarness.Now.AddDays(-3), DigestStatus.Skipped, DigestErrorKinds.NoNewItems);
        await world.EarlierDigestAsync(DigestHarness.Now.AddDays(-2), DigestStatus.Skipped, DigestErrorKinds.NoInterests);
        await world.EarlierDigestAsync(DigestHarness.Now.AddDays(-1), DigestStatus.Skipped, DigestErrorKinds.NoFeeds);
        using var harness = DigestHarness.Create(Db, [Answer(Good)]);

        for (var day = 0; day < 3; day++)
        {
            await harness.RunAsync();
            harness.Clock.Advance(TimeSpan.FromDays(1));
        }

        var rows = await world.DigestsAsync();
        Assert.Equal(
            [(checkedRow, DigestErrorKinds.NoNewItems), (rows[^1].Id, AiErrorKinds.NoKey)],
            rows.Select(d => (d.Id, d.ErrorKind!)));
        Assert.Equal(DigestHarness.Now.AddDays(2), rows[^1].StartedAt);

        // A run that makes a digest deletes nothing.
        await ApiKeyRows.SeedAsync(Db, DigestWorld.ApiKey);
        await world.SqlAsync($"UPDATE api_keys SET model = {DigestWorld.Model}");
        await world.ItemAsync(world.FeedA, "alpha", hoursAgo: -71);
        await harness.RunAsync();

        Assert.Equal(
            [(rows[0].Id, DigestStatus.Skipped), (rows[1].Id, DigestStatus.Skipped), ((await world.DigestAsync()).Id, DigestStatus.Ok)],
            (await world.DigestsAsync()).Select(d => (d.Id, d.Status)));
    }

    [Theory]
    [InlineData("pending", 2)]
    [InlineData("sent", 2)]
    [InlineData("failed", 1)] // it holds back no later email, so the row would stay for nothing
    [InlineData("cancelled", 1)]
    public async Task A_setup_skip_stays_only_while_its_email_waits_or_was_sent(string status, int rows)
    {
        var world = await DigestWorld.CreateAsync(Db, key: false);
        var anchor = await world.EarlierDigestAsync(DigestHarness.Now.AddDays(-1), DigestStatus.Skipped, AiErrorKinds.NoKey);
        await world.SqlAsync(
            $"""
            INSERT INTO notifications (kind, digest_id, status, attempts, next_attempt_at, created_at)
            VALUES ('key_invalid', {anchor}, {status}, 1, {DigestHarness.Now}, {DigestHarness.Now})
            """);
        using var harness = DigestHarness.Create(Db, [Answer(Good)]);

        await harness.RunAsync();

        Assert.Equal(rows, (await world.DigestsAsync()).Count);
    }

    [Fact]
    public async Task A_second_run_with_nothing_new_makes_no_request()
    {
        var (world, _) = await WorldAsync();
        using var harness = DigestHarness.Create(Db, [Answer(Json(Pick("1")))]);
        await harness.RunAsync();
        harness.Clock.Advance(TimeSpan.FromMinutes(11));
        var now = harness.Clock.GetUtcNow();
        await world.SqlAsync($"UPDATE schedules SET next_due_at = {now}, run_now_at = {now}");

        await harness.RunAsync();

        Assert.Single(harness.Handler.Requests);
        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Skipped, DigestErrorKinds.NoNewItems), (digest.Status, digest.ErrorKind));
    }

    [Fact]
    public async Task The_interests_saved_last_are_used_and_the_higher_id_wins_a_tie()
    {
        var (world, _) = await WorldAsync();
        await world.InterestsAsync("- [high] Older: one", DigestHarness.Now.AddMinutes(-1));
        await world.InterestsAsync("- [high] Newer: two", DigestHarness.Now.AddMinutes(-1));
        using var harness = DigestHarness.Create(Db, [Answer(Json())]);

        await harness.RunAsync();

        Assert.Contains("- [high] Newer: two", harness.UserMessage(0), StringComparison.Ordinal);
        Assert.DoesNotContain("Older", harness.UserMessage(0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saved_tabs_and_links_are_a_snapshot()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.ItemAsync(world.FeedA, "alpha", hoursAgo: 1);
        var beta = await world.ItemAsync(world.FeedB, "beta", hoursAgo: 2);
        await world.ItemAsync(world.FeedB, "gamma", hoursAgo: 3, noUrl: true);
        var pick = Pick("1", rule: PickValidator.Exceptional);
        pick["exceptional_reason"] = "It changes how every model is measured.";
        using var harness = DigestHarness.Create(Db, [Answer(WithStories([["1", "2", "3"]], pick))]);

        await harness.RunAsync();
        await world.InterestsAsync("## Research\n- [high] LLM evaluations: renamed", DigestHarness.Now.AddMinutes(1));

        var digest = await world.DigestAsync();
        Assert.Equal(["ai", "security", "other"], digest.Tabs.Select(t => t.Key));
        Assert.Equal("AI", digest.Tabs[0].Label);
        var saved = Assert.Single(await world.PicksAsync(digest.Id));
        Assert.Equal(("other", PickWeight.Exceptional, "It changes how every model is measured."), (saved.Tab, saved.Weight, saved.ExceptionalReason));
        // An item without an address has no link to show.
        Assert.Equal(
            [new AlsoCoveredLink("Feed B of reader", "The beta benchmark results", "https://site-beta.test/beta")],
            saved.AlsoCovered);
        Assert.NotEqual(beta, saved.ItemId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_needs_an_earlier_pick(bool earlier)
    {
        var (world, _) = await WorldAsync();
        if (earlier)
        {
            await world.EarlierDigestAsync(
                DigestHarness.Now.AddDays(-2), picks: new Pick { Title = "Before", Tab = "ai", PublishedAt = DigestHarness.Now.AddDays(-3) });
        }

        var pick = Pick("1");
        pick["update"] = true;
        using var harness = DigestHarness.Create(Db, [Answer(Json(pick))]);

        await harness.RunAsync();

        Assert.Equal(earlier, Assert.Single(await world.PicksAsync((await world.DigestAsync()).Id)).IsUpdate);
    }

    [Fact]
    public async Task A_NUL_in_the_models_words_is_dropped_and_does_not_fail_the_save()
    {
        var (world, _) = await WorldAsync();
        var pick = Pick("1");
        pick["summary"] = "Sum\0mary";
        pick["why"] = "Wh\0y";
        pick["exceptional_reason"] = "A reason with a \0 in it.";
        var answer = JsonSerializer.Serialize(new Dictionary<string, object> { ["headline"] = "Head\0line", ["picks"] = new[] { pick } });
        Assert.Contains("\\u0000", answer, StringComparison.Ordinal);
        using var harness = DigestHarness.Create(Db, [Answer(answer)]);

        await harness.RunAsync();

        var digest = await world.DigestAsync();
        Assert.Equal((DigestStatus.Ok, "Headline"), (digest.Status, digest.Headline));
        var saved = Assert.Single(await world.PicksAsync(digest.Id));
        Assert.Equal(("Summary", "Why", "A reason with a in it."), (saved.Summary, saved.Why, saved.ExceptionalReason));
    }

    private static async Task RunWithClockAsync(DigestHarness harness, TimeSpan step, Func<bool> mayAdvance)
    {
        var run = harness.RunAsync();
        for (var i = 0; i < 2000 && !run.IsCompleted; i++)
        {
            if (mayAdvance())
            {
                harness.Clock.Advance(step);
            }

            await Task.Delay(10, Ct);
        }

        Assert.True(run.IsCompleted, "The run did not finish.");
        await run;
    }
}
