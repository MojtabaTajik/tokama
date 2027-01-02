using Tokama.Features.Digests.Validation;
using Tokama.Shared.Ai;
using Tokama.Shared.Ai.Answers;
using Tokama.Shared.Interests;

namespace Tokama.Features.Digests.Ranking;

/// <summary>
/// One model call. <paramref name="Usage"/> is null when the call threw, <paramref name="Result"/> when no answer was
/// validated, and <paramref name="Error"/> is a <see cref="DigestErrorKinds"/> value when the round gave no result.
/// </summary>
public sealed record RankingRound(int Round, AiUsage? Usage, ValidationResult? Result, string? Error);

/// <summary>
/// <paramref name="Final"/> is the result of the round that won. <paramref name="Error"/> is set only when the first
/// round gave no result, and then <paramref name="Final"/> is null.
/// </summary>
public sealed record RankingOutcome(ValidationResult? Final, IReadOnlyList<RankingRound> Rounds, string? Error);

/// <summary>
/// The round loop: rank, check every pick, and send rejected picks back, unless each of them only found both places
/// taken (<see cref="PickValidator.MaxExceptional"/>). It is pure apart from <c>complete</c>, so
/// a recorded answer goes through the same prompt and the same rules. Ids in the result are prompt positions
/// (<see cref="RankingInput.Find"/>).
/// </summary>
public static class DigestRanking
{
    public const int MaxOutputTokens = 16_000;
    public const int MaxRepairRounds = 2;

    /// <summary>
    /// A failure of the first call propagates. A repair round that fails, or that accepts fewer picks, ends the loop and
    /// keeps the result before it. Cancellation always propagates.
    /// </summary>
    public static Task<RankingOutcome> RunAsync(
        RankingInput input,
        ParsedInterests interests,
        string modelId,
        Func<AiRequest, CancellationToken, Task<AiResult>> complete,
        CancellationToken ct) =>
        RunAsync(input, interests, modelId, MaxRepairRounds, complete, ct);

    /// <summary>The same with at most <paramref name="repairRounds"/> repair rounds; 0 sends one request.</summary>
    public static async Task<RankingOutcome> RunAsync(
        RankingInput input,
        ParsedInterests interests,
        string modelId,
        int repairRounds,
        Func<AiRequest, CancellationToken, Task<AiResult>> complete,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(interests);
        ArgumentNullException.ThrowIfNull(complete);

        var items = input.Items
            .Select((item, i) => (Id: RankingInput.PromptId(i), Item: new WindowItem(item.Title, item.Summary)))
            .ToDictionary(x => x.Id, x => x.Item, StringComparer.Ordinal);

        var (first, answer) = await RoundAsync(0, DigestPrompt.BuildUser(input, null, null)).ConfigureAwait(false);
        var rounds = new List<RankingRound> { first };
        if (first.Result is not { } best)
        {
            return new RankingOutcome(null, rounds, first.Error);
        }

        // A pick that found both places taken is over the limit, not badly written: another call is not paid for it.
        for (var n = 1; n <= repairRounds && best.Rejections.Any(
            r => r.Kind is not (RejectionKinds.NoStackMatch or RejectionKinds.TooManyExceptional)); n++)
        {
            RankingRound round;
            string? next = null;
            try
            {
                var message = DigestPrompt.BuildUser(input, answer, RejectionText.For(best));
                (round, next) = await RoundAsync(n, message).ConfigureAwait(false);
            }
            catch (AiException e)
            {
                round = new RankingRound(n, null, null, DigestErrorKinds.From(e));
            }

            rounds.Add(round);
            if (round.Result is not { } candidate || candidate.Picks.Count < best.Picks.Count)
            {
                break;
            }

            (best, answer) = (candidate, next);
        }

        return new RankingOutcome(best, rounds, null);

        async Task<(RankingRound Round, string? Answer)> RoundAsync(int n, string user)
        {
            // Over the limit, nothing is sent and the caller sees what a provider says about a prompt that is too long. No
            // provider said it, so the exception names none.
            if (PromptText.WireLength(DigestPrompt.System) + PromptText.WireLength(user) > DigestPrompt.MaxWireChars)
            {
                throw new AiContextTooLongException("");
            }

            var request = new AiRequest(
                modelId, DigestPrompt.System, user, MaxOutputTokens, new AiHints(CacheableSystemPrompt: true));
            var reply = await complete(request, ct).ConfigureAwait(false);

            // A cut-off or refused answer is never parsed, even when its text happens to be valid JSON.
            var error = reply.StopReason switch
            {
                AiStopReasons.MaxTokens => AiErrorKinds.AnswerTruncated,
                AiStopReasons.Refusal => AiErrorKinds.AiRefused,
                _ => null,
            };
            if (error is not null)
            {
                return (new RankingRound(n, reply.Usage, null, error), null);
            }

            try
            {
                using var document = AnswerParser.Extract(reply.Text, "picks");
                var result = PickValidator.Validate(document, items, interests);
                if (input.RecentPicks.Count == 0)
                {
                    // Nothing to follow up on.
                    result = result with { Picks = [.. result.Picks.Select(p => p with { Update = false })] };
                }

                // The model's own characters, without the prose or code fence around them.
                return (new RankingRound(n, reply.Usage, result, null), document.RootElement.GetRawText());
            }
            catch (BadModelAnswerException)
            {
                return (new RankingRound(n, reply.Usage, null, AiErrorKinds.BadModelAnswer), null);
            }
        }
    }
}
