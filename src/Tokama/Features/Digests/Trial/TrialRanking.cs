using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tokama.Features.Digests.Ranking;
using Tokama.Features.Digests.Run;
using Tokama.Features.Digests.Validation;
using Tokama.Shared.Ai;
using Tokama.Shared.Interests;
using Tokama.Shared.Secrets;

namespace Tokama.Features.Digests.Trial;

/// <summary>
/// A digest's ranking over articles that the caller chose: the same prompt and the same checks, without earlier picks,
/// feedback or repair rounds, and with nothing stored.
/// </summary>
internal sealed class TrialRanking(
    IApiKeySource apiKeys,
    AiRegistry registry,
    IOptionsMonitor<AiProviderOptions> providerOptions,
    TimeProvider time,
    ILogger<TrialRanking> logger) : ITrialRanking
{
    /// <summary>The time for the request and its one retry.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(10);

    private const int _assumedTextChars = 1500;
    private const double _charsPerToken = 3.2;
    private const int _assumedOutputTokens = 3500;

    public decimal? Estimate(TrialRequest request, bool promptCached)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Model(request.Provider, request.Model) is not { } model)
        {
            return null;
        }

        var chars = request.Interests.Length + request.Articles.Sum(a =>
            a.Title.Length + a.Source.Length + (a.Author?.Length ?? 0)
            + (a.Text.Length == 0 ? _assumedTextChars : a.Text.Length));
        var system = Tokens(DigestPrompt.System.Length);
        return AiCost.Calculate(model, new AiUsage(
            Tokens(chars), _assumedOutputTokens, promptCached ? system : 0, promptCached ? 0 : system));

        static int Tokens(int chars) => (int)(chars / _charsPerToken);
    }

    public async Task<TrialOutcome> RunAsync(TrialRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        ResolvedApiKey? key;
        try
        {
            key = await apiKeys.GetAsync(ct);
        }
        catch (SecretUnreadableException)
        {
            return Failed(AiErrorKinds.KeyUnreadable);
        }

        if (key is null)
        {
            return Failed(AiErrorKinds.NoKey);
        }

        // Another key or model than the caller's would not compare with its other run.
        if (key.Provider != request.Provider || key.Model != request.Model
            || registry.Find(key.Provider) is not { } provider || Model(key.Provider, key.Model) is not { } model)
        {
            return Failed(AiErrorKinds.ModelUnavailable);
        }

        List<TrialArticle> articles = [.. request.Articles.OrderBy(a => a.Position)];
        var input = new RankingInput(request.Date, request.Interests, [], [], [],
        [
            .. articles.Select(a => new RankingItem(
                a.Position.ToString(System.Globalization.CultureInfo.InvariantCulture),
                a.Title, a.Source, a.Published, a.Text, a.Author)),
        ]);

        using var budget = new CancellationTokenSource(Budget, time);
        var calls = new ProviderCall(
            provider, apiKeys, providerOptions.Get(provider.Id).Timeout, time, time.GetUtcNow() + Budget,
            logger, digestId: 0, _ => Task.CompletedTask, budget.Token);
        try
        {
            var outcome = await DigestRanking.RunAsync(
                input, InterestsParser.Parse(request.Interests), model.Id, repairRounds: 0, calls.Attempt(key), ct);
            // A cut-off or unreadable answer is paid for too.
            return Answered(outcome.Final is { } final ? Picks(final, articles, input) : null, outcome.Error);
        }
        catch (AiException e)
        {
            return Failed(AiErrorKinds.From(e));
        }
#pragma warning disable CA1031 // Whatever failed, the cost of an answer that came must not be lost.
        catch (Exception e) when (e is not OperationCanceledException && calls.Usages.Count > 0)
#pragma warning restore CA1031
        {
            logger.TrialCrashed(e.GetType().Name, e.StackTrace);
            return Answered(null, DigestErrorKinds.InternalError);
        }

        TrialOutcome Answered(List<TrialPick>? picks, string? errorKind)
        {
            var usage = calls.Usages.Count > 0 ? calls.Usages[^1] : null;
            return new TrialOutcome(picks, errorKind, usage, usage is null ? 0 : AiCost.Calculate(model, usage));
        }
    }

    /// <summary>
    /// What the model meant to pick, each article once. A pick refused only for how it was written counts too, because
    /// a digest would get it right in a repair round, which a trial does not have. The limit on exceptional picks holds
    /// for both kinds together, the accepted ones first.
    /// </summary>
    private static List<TrialPick> Picks(ValidationResult result, List<TrialArticle> articles, RankingInput input)
    {
        var picks = new Dictionary<int, TrialPick>();
        var exceptional = 0;
        foreach (var pick in result.Picks)
        {
            var unlisted = pick.Rule == PickValidator.Exceptional;
            exceptional += unlisted ? 1 : 0;
            Add(pick.Id, unlisted ? null : pick.Rule);
        }

        foreach (var rejected in result.Rejections)
        {
            if (rejected.Kind is RejectionKinds.UnknownRule or RejectionKinds.NeedsReason or RejectionKinds.EvidenceCount
                or RejectionKinds.ShortQuote or RejectionKinds.QuoteNotFound)
            {
                // Of these, only an unknown rule and an exceptional pick come without a topic.
                if (rejected.Topic is not null || rejected.Kind == RejectionKinds.UnknownRule)
                {
                    Add(rejected.ItemId, rejected.Topic);
                }
                else if (exceptional < PickValidator.MaxExceptional && Add(rejected.ItemId, null))
                {
                    exceptional++;
                }
            }
        }

        return [.. picks.Values.OrderBy(p => p.Position)];

        bool Add(string promptId, string? topic)
        {
            // The validator only returns ids of the input.
            var position = int.Parse(input.Find(promptId)!.Key, System.Globalization.CultureInfo.InvariantCulture);
            return picks.TryAdd(position, new TrialPick(position, topic));
        }
    }

    private AiModel? Model(string provider, string model) =>
        registry.Find(provider)?.Models.FirstOrDefault(m => m.Enabled && m.Id == model);

    private static TrialOutcome Failed(string errorKind) => new(null, errorKind, null, 0);
}
