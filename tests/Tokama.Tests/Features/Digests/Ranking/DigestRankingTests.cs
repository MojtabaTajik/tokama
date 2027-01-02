using Tokama.Features.Digests.Ranking;
using Tokama.Features.Digests.Validation;
using Tokama.Shared.Ai;
using Tokama.Shared.Interests;
using static Tokama.Tests.Features.Digests.DigestAnswers;

namespace Tokama.Tests.Features.Digests.Ranking;

/// <summary>The round loop, with a scripted model and no database.</summary>
public sealed class DigestRankingTests
{
    private static readonly AiUsage _usage = new(10, 20, 0, 0);
    private static readonly ParsedInterests _parsed = InterestsParser.Parse(InterestsText);

    private static readonly RankingInput _input = new(
        new DateOnly(2026, 12, 21),
        InterestsText,
        [],
        [],
        [],
        [.. new[] { "alpha", "beta", "gamma" }.Select(m => new RankingItem($"key-canary-{m}", $"The {m} benchmark results", "Feed", null, Text(m), null))]);

    private readonly List<AiRequest> _requests = [];

    private Task<RankingOutcome> RunAsync(RankingInput input, params Func<AiResult>[] replies) => DigestRanking.RunAsync(
        input,
        _parsed,
        "model-x",
        (request, _) =>
        {
            _requests.Add(request);
            return Task.FromResult(replies[_requests.Count - 1]());
        },
        TestContext.Current.CancellationToken);

    private static Func<AiResult> Reply(string text, string stop = "end_turn") => () => new AiResult(text, stop, _usage);

    private static Func<AiResult> Throws(Exception e) => () => throw e;

    private static string OneGoodOneBad => Json(Pick("1"), Pick("2", Unsupported));

    [Fact]
    public async Task A_rejected_pick_is_sent_back_and_the_fixed_answer_wins()
    {
        var outcome = await RunAsync(_input, Reply(OneGoodOneBad), Reply(Json(Pick("1"), Pick("2"))));

        Assert.Null(outcome.Error);
        Assert.Equal(["1", "2"], outcome.Final!.Picks.Select(p => p.Id));
        Assert.Equal([0, 1], outcome.Rounds.Select(r => r.Round));
        Assert.Equal(RejectionKinds.QuoteNotFound, Assert.Single(outcome.Rounds[0].Result!.Rejections).Kind);
        Assert.All(outcome.Rounds, r => Assert.Equal(_usage, r.Usage));
        Assert.All(_requests, r =>
        {
            Assert.Equal(("model-x", DigestRanking.MaxOutputTokens), (r.ModelId, r.MaxOutputTokens));
            Assert.Equal(new AiHints(CacheableSystemPrompt: true), r.Hints);
            Assert.Equal(DigestPrompt.System, r.System);
            Assert.DoesNotContain("key-canary", r.User, StringComparison.Ordinal);
        });
        Assert.DoesNotContain("<previous_picks>", _requests[0].User, StringComparison.Ordinal);
        Assert.Contains("<rejections>\npick 1 (2) REJECTED: evidence quote not found", _requests[1].User, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_first_prompt_that_is_too_large_as_sent_is_not_sent()
    {
        var input = _input with { Interests = new string('\u00e9', 400_000) }; // 2,400,000 characters as sent

        await Assert.ThrowsAsync<AiContextTooLongException>(() => RunAsync(input, Reply(Json(Pick("1")))));

        Assert.Empty(_requests);
    }

    [Fact]
    public async Task At_most_two_repair_rounds_are_made()
    {
        var outcome = await RunAsync(_input, Reply(OneGoodOneBad), Reply(OneGoodOneBad), Reply(OneGoodOneBad), Reply(Json(Pick("1"), Pick("2"))));

        Assert.Equal(3, _requests.Count);
        Assert.Equal(3, outcome.Rounds.Count);
        Assert.Equal("1", Assert.Single(outcome.Final!.Picks).Id);
    }

    [Fact]
    public async Task An_unknown_item_id_is_skipped_without_a_repair_round()
    {
        var outcome = await RunAsync(_input, Reply(Json(Pick("4"), Pick("key-canary-alpha"))));

        Assert.Single(_requests);
        Assert.Empty(outcome.Final!.Picks);
    }

    [Theory]
    [InlineData("max_tokens", AiErrorKinds.AnswerTruncated)]
    [InlineData("refusal", AiErrorKinds.AiRefused)]
    public async Task A_cut_off_or_refused_answer_is_never_parsed(string stop, string error)
    {
        var first = await RunAsync(_input, Reply(Json(Pick("1")), stop));

        Assert.Equal(error, first.Error);
        Assert.Null(first.Final);
        Assert.Equal(_usage, Assert.Single(first.Rounds).Usage); // the call was paid for

        _requests.Clear();
        var repair = await RunAsync(_input, Reply(OneGoodOneBad), Reply(Json(Pick("1"), Pick("2")), stop));

        Assert.Null(repair.Error);
        Assert.Equal("1", Assert.Single(repair.Final!.Picks).Id);
        Assert.Equal(error, repair.Rounds[1].Error);
    }

    [Fact]
    public async Task A_bad_answer_fails_the_first_round_and_keeps_the_result_in_a_repair_round()
    {
        var first = await RunAsync(_input, Reply("not json"));
        Assert.Equal((AiErrorKinds.BadModelAnswer, null), (first.Error, first.Final));

        _requests.Clear();
        var repair = await RunAsync(_input, Reply(OneGoodOneBad), Reply("{\"picks\": 3}"));

        Assert.Equal("1", Assert.Single(repair.Final!.Picks).Id);
        Assert.Equal(AiErrorKinds.BadModelAnswer, repair.Rounds[1].Error);
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public async Task A_provider_failure_propagates_from_the_first_round_and_ends_a_repair_round()
    {
        var thrown = new AiInvalidKeyException("anthropic");
        Assert.Same(thrown, await Assert.ThrowsAsync<AiInvalidKeyException>(() => RunAsync(_input, Throws(thrown))));

        _requests.Clear();
        var repair = await RunAsync(_input, Reply(OneGoodOneBad), Throws(thrown));

        Assert.Null(repair.Error);
        Assert.Equal("1", Assert.Single(repair.Final!.Picks).Id);
        Assert.Equal(new RankingRound(1, null, null, AiErrorKinds.KeyInvalid), repair.Rounds[1]);

        _requests.Clear();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => RunAsync(_input, Reply(OneGoodOneBad), Throws(new OperationCanceledException())));
    }

    [Fact]
    public async Task A_repair_round_that_accepts_fewer_picks_is_not_adopted()
    {
        var outcome = await RunAsync(
            _input,
            Reply(Json(Pick("1"), Pick("2"), Pick("3", Unsupported))),
            Reply(Json(Pick("1"), Pick("3", Unsupported))),
            Reply(Json(Pick("1"), Pick("2"), Pick("3"))));

        Assert.Equal(["1", "2"], outcome.Final!.Picks.Select(p => p.Id));
        Assert.Equal(2, _requests.Count);
        Assert.NotNull(outcome.Rounds[1].Result);
    }

    [Fact]
    public async Task The_previous_picks_are_the_json_object_without_the_prose_around_it()
    {
        var answer = "Here are my picks.\n```json\n" + OneGoodOneBad + "\n```\nDone.";

        await RunAsync(_input, Reply(answer), Reply(Json(Pick("1"), Pick("2"))));

        var sent = _requests[1].User.Split("<previous_picks>\n")[1].Split("\n</previous_picks>")[0];
        Assert.Equal(OneGoodOneBad, sent);
    }

    [Fact]
    public async Task The_update_flag_needs_an_earlier_pick_to_follow_up_on()
    {
        var pick = Pick("1");
        pick["update"] = true;

        var without = await RunAsync(_input, Reply(Json(pick)));
        Assert.False(Assert.Single(without.Final!.Picks).Update);
        Assert.False(Assert.Single(without.Rounds[0].Result!.Picks).Update);

        _requests.Clear();
        var with = await RunAsync(
            _input with { RecentPicks = [new RecentPick(new DateOnly(2026, 12, 20), "AI", "", "Earlier", null)] }, Reply(Json(pick)));
        Assert.True(Assert.Single(with.Final!.Picks).Update);
    }
}
