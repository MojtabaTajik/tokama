using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tokama.Features.Digests.Trial;
using Tokama.Features.Digests.Validation;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Saves;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Digests.Trial;

public sealed class TrialRankingTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private static readonly TrialRequest _request = new(
        "anthropic", DigestWorld.Model, new DateOnly(2026, 12, 20), DigestAnswers.InterestsText,
        [
            Article(2, "beta"), Article(1, "alpha"), Article(3, "gamma"), Article(4, "delta"), Article(5, "epsilon"),
            Article(6, "zeta"), Article(7, "eta"), Article(8, "theta") with { Text = "Too short to judge." },
        ]);

    private static TrialArticle Article(int position, string marker) => new(
        position, $"The {marker} benchmark results", "The Invented Journal", DigestHarness.Now.AddDays(-2),
        DigestAnswers.Text(marker), null);

    private static async Task<TrialOutcome> RunAsync(DigestHarness harness, TrialRequest request)
    {
        await using var scope = harness.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ITrialRanking>().RunAsync(request, Ct);
    }

    [Fact]
    public async Task A_trial_sends_the_given_articles_and_nothing_the_reader_did_before()
    {
        var world = await DigestWorld.CreateAsync(Db);
        var items = await world.FourItemsAsync();
        var earlier = await world.EarlierDigestAsync(
            DigestHarness.Now.AddDays(-1),
            picks: [.. items.Take(2).Select((id, i) => new Pick
            {
                ItemId = id,
                Tab = "ai",
                Rule = DigestAnswers.Topic,
                Weight = PickWeight.High,
                Title = $"canary-earlier-pick-{i}",
                SourceTitle = "canary-source",
                Summary = "canary-pick-summary",
                Evidence = [],
                PublishedAt = DigestHarness.Now.AddDays(-2),
            })]);
        var picks = await world.PicksAsync(earlier);
        await using (var context = Db.NewContext())
        {
            context.PickStates.Add(new PickState
            {
                PickId = picks[0].Id,
                Rating = PickRating.WorthIt,
                RatedAt = DigestHarness.Now.AddHours(-1),
            });
            context.PickStates.Add(new PickState
            {
                PickId = picks[1].Id,
                Rating = PickRating.NotInterested,
                Reason = RatingReason.OffTopic,
                RatedAt = DigestHarness.Now.AddHours(-1),
            });
            await context.SaveChangesAsync(Ct);
        }

        await SavesPageKit.SeedAsync(Db, "canary saved", DigestHarness.Now.AddHours(-1));

        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(DigestAnswers.Json())]);
        var outcome = await RunAsync(harness, _request);

        Assert.Empty(outcome.Picks!);
        Assert.Single(harness.Handler.Requests);
        var sent = harness.UserMessage(0);
        Assert.Contains("<recent_picks>\n[]\n</recent_picks>", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("<not_interested>", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("<liked>", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", harness.Handler.Requests[0].Body, StringComparison.Ordinal);
        // In the order of their positions, whatever order they came in.
        Assert.True(sent.IndexOf("The alpha", StringComparison.Ordinal) < sent.IndexOf("The beta", StringComparison.Ordinal));
    }

    // A trial is not saved, so nothing is merged: the reader sees what the model picked.
    [Fact]
    public async Task Two_picks_of_one_story_both_count()
    {
        await DigestWorld.CreateAsync(Db);
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer(DigestAnswers.WithStories([["1", "2"]], DigestAnswers.Pick("1"), DigestAnswers.Pick("2")))]);

        var outcome = await RunAsync(harness, _request);

        Assert.Equal(2, outcome.Picks!.Count);
    }

    [Fact]
    public async Task A_pick_refused_for_its_form_counts_and_no_repair_is_asked_for()
    {
        await DigestWorld.CreateAsync(Db);
        var withoutReason = DigestAnswers.Pick("4");
        withoutReason["rule"] = "exceptional";
        var noEvidence = DigestAnswers.Pick("6");
        noEvidence["evidence"] = Array.Empty<string>();
        var answer = DigestAnswers.Json(
            DigestAnswers.Pick("1"),
            DigestAnswers.Pick("2", DigestAnswers.Unsupported),
            DigestAnswers.Pick("3", rule: "Not a topic of the list"),
            withoutReason,
            DigestAnswers.Pick("5", quote: "too short"),
            noEvidence,
            DigestAnswers.Pick("7", rule: "Exploited vulnerabilities that affect Kubernetes"),
            DigestAnswers.Pick("8"),
            DigestAnswers.Pick("2"));
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(answer)]);

        var outcome = await RunAsync(harness, _request);

        // 7 names nothing from the stack and takes one of the two places, so 4 takes the other. 8 has too little text: a
        // digest would leave it out too. 2 is listed once, as the pick that passed.
        Assert.Equal(
            [
                new TrialPick(1, DigestAnswers.Topic), new TrialPick(2, DigestAnswers.Topic), new TrialPick(3, null),
                new TrialPick(4, null), new TrialPick(5, DigestAnswers.Topic), new TrialPick(6, DigestAnswers.Topic),
                new TrialPick(7, "Exploited vulnerabilities that affect Kubernetes"),
            ],
            outcome.Picks!);
        Assert.Single(harness.Handler.Requests);
        Assert.Null(outcome.ErrorKind);
        Assert.True(outcome.CostUsd > 0);
    }

    // A pick refused for its form is listed first, so that it finds a place when the validator reads it. The two picks
    // from outside the stack that follow take both, and the trial must not count a third, of either kind.
    [Theory]
    [InlineData(PickValidator.Exceptional, DigestAnswers.Quote)] // no reason
    [InlineData("Exploited vulnerabilities that affect Kubernetes", DigestAnswers.Unsupported)]
    public async Task A_pick_refused_for_its_form_gets_no_third_place_in_a_trial(string rule, string quote)
    {
        await DigestWorld.CreateAsync(Db);
        const string stack = "Exploited vulnerabilities that affect Kubernetes";
        using var harness = DigestHarness.Create(Db,
        [
            DigestHarness.Answer(DigestAnswers.Json(
                DigestAnswers.Pick("3", quote, rule), DigestAnswers.Pick("1", rule: stack),
                DigestAnswers.Pick("2", rule: stack))),
        ]);

        var outcome = await RunAsync(harness, _request);

        Assert.Equal([new TrialPick(1, stack), new TrialPick(2, stack)], outcome.Picks!);
    }

    // Whether each exceptional pick, in turn, gives the reason it needs.
    [Theory]
    [InlineData(new[] { false, true, true }, new[] { 2, 3 })]
    [InlineData(new[] { true, true, true }, new[] { 1, 2 })]
    [InlineData(new[] { false, true }, new[] { 1, 2 })]
    [InlineData(new[] { false, false, false }, new[] { 1, 2 })]
    public async Task No_more_exceptional_picks_count_than_a_digest_can_have(bool[] reasons, int[] counted)
    {
        await DigestWorld.CreateAsync(Db);
        var answer = DigestAnswers.Json([.. reasons.Select((reason, i) =>
        {
            var pick = DigestAnswers.Pick($"{i + 1}");
            pick["rule"] = "exceptional";
            if (reason)
            {
                pick["exceptional_reason"] = "A result that changes how the whole field measures.";
            }

            return pick;
        })]);
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(answer)]);

        var outcome = await RunAsync(harness, _request);

        Assert.Equal(counted.Select(position => new TrialPick(position, null)), outcome.Picks!);
    }

    [Theory]
    [InlineData("complete-max-tokens", AiErrorKinds.AnswerTruncated)]
    [InlineData("complete-refusal", AiErrorKinds.AiRefused)]
    [InlineData(null, AiErrorKinds.BadModelAnswer)]
    public async Task An_answer_that_cannot_be_used_keeps_its_cost(string? fixture, string errorKind)
    {
        await DigestWorld.CreateAsync(Db);
        var step = fixture is null ? DigestHarness.Answer("No list here.") : StubStep.Respond(fixture);
        using var harness = DigestHarness.Create(Db, [step]);

        var outcome = await RunAsync(harness, _request);

        Assert.Equal(errorKind, outcome.ErrorKind);
        Assert.Null(outcome.Picks);
        Assert.NotNull(outcome.Usage);
        Assert.True(outcome.CostUsd > 0);
    }

    [Theory]
    [InlineData("error-credit-balance", AiErrorKinds.AiQuotaExhausted)]
    [InlineData("error-invalid-key", AiErrorKinds.KeyInvalid)]
    public async Task A_refused_call_costs_nothing(string fixture, string errorKind)
    {
        await DigestWorld.CreateAsync(Db);
        using var harness = DigestHarness.Create(Db, [StubStep.Respond(fixture)]);

        var outcome = await RunAsync(harness, _request);

        Assert.Equal((errorKind, null, 0m), (outcome.ErrorKind, outcome.Usage, outcome.CostUsd));
        await using var context = Db.NewContext();
        Assert.Equal(
            errorKind == AiErrorKinds.KeyInvalid ? ApiKeyStatus.Invalid : ApiKeyStatus.Valid,
            context.ApiKeys.Single().Status);
    }

    [Fact]
    public async Task A_crash_after_the_answer_keeps_what_it_cost()
    {
        await DigestWorld.CreateAsync(Db);
        using var harness = DigestHarness.Create(Db, []);
        await using var scope = harness.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var options = services.GetRequiredService<IOptionsMonitor<AiProviderOptions>>();
        var registry = new AiRegistry(
            new ServiceCollection().AddSingleton<NoTextProvider>().BuildServiceProvider(),
            [new AiProviderRegistration("anthropic", typeof(NoTextProvider))], options);
        var ranking = new TrialRanking(
            services.GetRequiredService<IApiKeySource>(), registry, options, harness.Clock,
            NullLogger<TrialRanking>.Instance);

        var outcome = await ranking.RunAsync(_request, Ct);

        Assert.Equal(("internal_error", NoTextProvider.Usage), (outcome.ErrorKind, outcome.Usage));
        Assert.True(outcome.CostUsd > 0);
        Assert.Null(outcome.Picks);
    }

    /// <summary>Answers with usage and without a text, which the code that reads the answer does not expect.</summary>
    private sealed class NoTextProvider : IAiProvider
    {
        public static readonly AiUsage Usage = new(1000, 100, 0, 0);

        public string Id => "anthropic";

        public IReadOnlyList<AiModel> Models { get; } =
            [new(DigestWorld.Model, "Test", true, 1_000_000, 100_000, new AiPrice(2, 10, 1, 2))];

        public Task<KeyCheck> CheckKeyAsync(string apiKey, string modelId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AiResult> CompleteAsync(AiRequest request, string apiKey, CancellationToken ct) =>
            Task.FromResult(new AiResult(null!, "end_turn", Usage));
    }

    [Fact]
    public async Task Another_model_than_the_keys_one_is_never_called()
    {
        await DigestWorld.CreateAsync(Db);
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(DigestAnswers.Json())]);

        var outcome = await RunAsync(harness, _request with { Model = "another-model" });

        Assert.Equal(AiErrorKinds.ModelUnavailable, outcome.ErrorKind);
        Assert.Empty(harness.Handler.Requests);
    }

    [Fact]
    public async Task The_price_of_twenty_articles_is_some_cents_and_less_with_the_prompt_cached()
    {
        using var harness = DigestHarness.Create(Db, []);
        await using var scope = harness.Services.CreateAsyncScope();
        var ranking = scope.ServiceProvider.GetRequiredService<ITrialRanking>();
        var request = _request with
        {
            Articles = [.. Enumerable.Range(1, 20).Select(i => Article(i, $"n{i}") with { Text = new string('a', 1500) })],
        };

        var first = ranking.Estimate(request, promptCached: false)!.Value;
        var second = ranking.Estimate(request, promptCached: true)!.Value;

        Assert.InRange(second, 0.02m, first);
        Assert.True(second < first);
        Assert.InRange(first + second, 0.08m, 0.16m);
        Assert.Null(ranking.Estimate(request with { Model = "another-model" }, promptCached: false));
    }
}
