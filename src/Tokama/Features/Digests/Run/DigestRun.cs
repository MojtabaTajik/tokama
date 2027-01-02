using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tokama.Features.Digests.Ranking;
using Tokama.Features.Digests.Validation;
using Tokama.Features.Digests.Window;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Interests;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Secrets;

namespace Tokama.Features.Digests.Run;

/// <summary>
/// One claimed schedule: checks what a digest needs, ranks the window and saves the result. Scoped, one per run.
/// Every way out except shutdown ends the digest row and advances the schedule.
/// </summary>
internal sealed class DigestRun(
    DigestStore store,
    IApiKeySource apiKeys,
    AiRegistry registry,
    IOptions<DigestsOptions> options,
    IOptionsMonitor<AiProviderOptions> providerOptions,
    TimeProvider time,
    ILogger<DigestRun> logger)
{
    /// <summary>How the run ended and the rows that go with it.</summary>
    private sealed record Built(
        DigestStatus Status,
        string? ErrorKind = null,
        IReadOnlyList<Pick>? Picks = null,
        IReadOnlyList<DigestItem>? Items = null,
        IReadOnlyList<DigestRejection>? Rejections = null,
        int Rounds = 0);

    private static Built Skip(string errorKind) => new(DigestStatus.Skipped, errorKind);

    private static Built Fail(string errorKind, int rounds = 0) => new(DigestStatus.Failed, errorKind, Rounds: rounds);

    private ProviderCall? _calls;
    private AiModel? _model;

    public async Task RunAsync(WorkClaim claim, CancellationToken stopping)
    {
        var started = time.GetTimestamp();
        Digest? digest = null;
        try
        {
            if (await store.StartAsync(claim, stopping) is not { } run)
            {
                logger.LeaseLost(0);
                return;
            }

            digest = run.Digest;
            if (digest.Status == DigestStatus.Skipped)
            {
                logger.Skipped(digest.Id, DigestErrorKinds.RunLimit);
                return;
            }

            if (digest.Status == DigestStatus.Failed)
            {
                logger.StoppedAfterAbandoned(digest.Id);
                return;
            }

            var (trigger, hours) = (digest.Trigger.ToString(), Math.Round((digest.WindowEnd - digest.WindowStart).TotalHours, 1));
            logger.Started(digest.Id, trigger, hours);
            var built = await BuildAsync(digest, run.Schedule.TimeZone, stopping);
            try
            {
                await FinishAsync(claim, digest, built, started, stopping);
            }
#pragma warning disable CA1031 // Whatever failed, a paid result is worth one more save.
            catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
#pragma warning restore CA1031
            {
                // The model call is long, so the pooled connection may have died meanwhile. The lease check in the
                // save keeps a second attempt from saving twice.
                var failure = ex.GetType().Name;
                logger.SaveRetried(digest.Id, failure);
                await FinishAsync(claim, digest, built, started, stopping);
            }
        }
#pragma warning disable CA1031 // A failure of any kind must still end the digest and advance the schedule.
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
#pragma warning restore CA1031
        {
            Crashed(digest?.Id ?? 0, ex);
            if (digest is null)
            {
                return; // nothing was started: the lease runs out and the schedule is claimed again
            }

            // What the run had worked out stays (provider, model, counts, usage); what it had picked does not.
            digest.Headline = null;
            digest.Tabs = [];
            try
            {
                await FinishAsync(claim, digest, Fail(DigestErrorKinds.InternalError), started, stopping);
            }
#pragma warning disable CA1031 // The lease expiry and the stop rule cover a finish that cannot be saved.
            catch (Exception again) when (again is not OperationCanceledException || !stopping.IsCancellationRequested)
#pragma warning restore CA1031
            {
                Crashed(digest.Id, again);
            }
        }
    }

    private async Task<Built> BuildAsync(Digest digest, string timeZone, CancellationToken stopping)
    {
        ResolvedApiKey? key;
        try
        {
            key = await apiKeys.GetAsync(stopping);
        }
        catch (SecretUnreadableException)
        {
            // GetAsync has already marked the row where that is right.
            return Fail(AiErrorKinds.KeyUnreadable);
        }

        if (key is null)
        {
            return Skip(AiErrorKinds.NoKey);
        }

        var provider = registry.Find(key.Provider);
        _model = provider?.Models.FirstOrDefault(m => m.Enabled && m.Id == key.Model);
        if (provider is null || _model is null)
        {
            return Fail(AiErrorKinds.ModelUnavailable);
        }

        (digest.Provider, digest.Model) = (provider.Id, _model.Id);

        var text = await store.InterestsAsync(stopping);
        var interests = text is null ? null : InterestsParser.Parse(text);
        if (interests is null || interests.Topics.Count == 0)
        {
            return Skip(DigestErrorKinds.NoInterests);
        }

        if (!await store.HasFeedsAsync(stopping))
        {
            return Skip(DigestErrorKinds.NoFeeds);
        }

        var caps = options.Value.Caps;
        // Twice the cap: half of a feed's newest rows may be copies of other feeds' stories and it still fills its share.
        var (candidates, notRead) = await store.CandidatesAsync(digest, caps.MinJudgeableChars, 2 * caps.MaxPerFeed, stopping);
        if (candidates.Count == 0)
        {
            return Skip(DigestErrorKinds.NoNewItems);
        }

        var selection = Select(digest, WindowSelector.Select(candidates, caps, _model), notRead);
        if (selection.Items.Count == 0)
        {
            return Fail(DigestErrorKinds.WindowTooLarge);
        }

        var recent = await store.RecentPicksAsync(digest, timeZone, stopping);
        var disliked = await store.NotInterestedAsync(digest, stopping);
        var liked = await store.LikedAsync(digest, selection.Items, stopping);
        var today = DateOnly.FromDateTime(ScheduleMath.ToLocal(timeZone, digest.StartedAt).DateTime);

        using var budget = new CancellationTokenSource(DigestRunner.Budget, time);
        _calls = new ProviderCall(
            provider, apiKeys, providerOptions.Get(provider.Id).Timeout, time, time.GetUtcNow() + DigestRunner.Budget,
            logger, digest.Id, usages => store.SaveUsageAsync(digest, usages, _model), budget.Token);
        var complete = _calls.Attempt(key);

        var (sent, input, outcome) = await RankAsync(selection);
        // Too long: what the reader's answers add goes first, before any item.
        while (outcome is null && input.WithLessFeedback() is { } less)
        {
            (disliked, liked) = ([.. less.NotInterested], [.. less.Liked]);
            complete = _calls.Attempt(key);
            (sent, input, outcome) = await RankAsync(selection);
        }

        if (outcome is null && selection.Items.Count >= 2)
        {
            // The window did not fit the model: once more with half the items, their excerpts no longer than before.
            var half = caps with { MaxItems = selection.Items.Count / 2 };
            selection = Select(digest, WindowSelector.Select(candidates, half, _model, selection.ExcerptChars), notRead);
            complete = _calls.Attempt(key);
            (sent, input, outcome) = await RankAsync(selection);
        }

        if (outcome is null)
        {
            return Fail(DigestErrorKinds.WindowTooLarge);
        }

        LogRounds(digest.Id, outcome);
        return outcome.Final is { } final
            ? Save(digest, interests, sent, input, final, outcome.Rounds)
            : Fail(outcome.Error!, outcome.Rounds.Count);

        // A null outcome: the prompt was longer than the model's context window.
        async Task<(List<SentItem> Sent, RankingInput Input, RankingOutcome? Outcome)> RankAsync(WindowSelection window)
        {
            var items = await store.ItemsAsync(window, stopping);
            var ranking = new RankingInput(today, text!, recent, disliked, liked, [.. items.Select(i => i.Ranking)]);
            if (ranking.WireEstimate() > DigestPrompt.MaxWireChars)
            {
                return (items, ranking, null); // too long already, so the prompt is not built
            }

            try
            {
                return (items, ranking, await DigestRanking.RunAsync(ranking, interests, _model.Id, complete, stopping));
            }
            catch (AiContextTooLongException)
            {
                return (items, ranking, null);
            }
            catch (AiException e)
            {
                return (items, ranking, new RankingOutcome(null, [], DigestErrorKinds.From(e)));
            }
        }
    }

    // What was not read is new too: the reader's count includes it, though it was not de-duplicated.
    private static WindowSelection Select(Digest digest, WindowSelection selection, int notRead)
    {
        digest.ItemsInWindow = selection.ItemsInWindow + notRead;
        digest.ItemsConsidered = selection.Items.Count;
        digest.ItemsDropped = selection.ItemsDropped + notRead;
        digest.ExcerptChars = selection.ExcerptChars;
        return selection;
    }

    private static Built Save(
        Digest digest,
        ParsedInterests interests,
        List<SentItem> sent,
        RankingInput input,
        ValidationResult final,
        IReadOnlyList<RankingRound> rounds)
    {
        var byKey = sent.ToDictionary(i => i.Ranking.Key, StringComparer.Ordinal);
        SentItem Item(string promptId) => byKey[input.Find(promptId)!.Key];
        var merged = StoryMerge.Apply(final);

        List<Pick> picks =
        [
            .. merged.Picks.Select(pick =>
            {
                var item = Item(pick.Id);
                return new Pick
                {
                    DigestId = digest.Id,
                    ItemId = item.Id,
                    Rank = (short)pick.Rank,
                    Tab = pick.Tab,
                    Rule = pick.Rule,
                    Weight = Weight(pick.Weight),
                    IsUrgent = pick.Urgent,
                    IsUpdate = pick.Update,
                    ExceptionalReason = pick.ExceptionalReason,
                    Summary = pick.Summary,
                    Why = pick.Why,
                    Evidence = [.. pick.Evidence],
                    AlsoCovered = OtherSources(item, [.. pick.AlsoCovered.Select(Item)]),
                    Title = item.Ranking.Title,
                    SourceTitle = item.Ranking.Source,
                    Url = item.Url,
                    Author = item.Ranking.Author,
                    PublishedAt = item.PublishedAt,
                };
            }),
        ];

        List<DigestItem> items =
        [
            .. sent.Select((item, i) => new DigestItem
            {
                DigestId = digest.Id,
                ItemId = item.Id,
                Score = final.Scores.TryGetValue(RankingInput.PromptId(i), out var score) ? (short)score : null,
            }),
        ];

        List<DigestRejection> rejections =
        [
            .. rounds.SelectMany(round => (round.Result?.Rejections ?? [])
                .GroupBy(r => r.Kind)
                .Select(kind => new DigestRejection
                {
                    DigestId = digest.Id,
                    Round = (short)round.Round,
                    Kind = kind.Key,
                    Count = kind.Count(),
                })),
        ];

        digest.Headline = final.Headline.Length == 0 ? null : final.Headline;
        digest.Tabs = [.. interests.Groups.Select(g => new DigestTab(g.Key, g.Label))];
        if (picks.Exists(p => p.Tab == PickValidator.OtherTab))
        {
            digest.Tabs.Add(new DigestTab(PickValidator.OtherTab, "Other"));
        }

        return new Built(DigestStatus.Ok, null, picks, items, rejections, rounds.Count);
    }

    /// <summary>
    /// The copies of the picked article, then each other article of its story with its own copies. Every article of the
    /// story is kept; of the copies that code found, one for each source that is not named yet. An article without an
    /// address can't be linked.
    /// </summary>
    private static List<AlsoCoveredLink> OtherSources(SentItem pick, IReadOnlyList<SentItem> others)
    {
        var named = others.Where(o => o.Url is not null).Select(o => o.Ranking.Source).Append(pick.Ranking.Source)
            .ToHashSet(StringComparer.Ordinal);
        IEnumerable<SourceLink> New(IReadOnlyList<SourceLink> copies) =>
            copies.Where(c => c.Url is not null && named.Add(c.Source));

        return
        [
            .. New(pick.Copies)
                .Concat(others.SelectMany(o =>
                    New(o.Copies).Prepend(new SourceLink(o.Ranking.Source, o.Ranking.Title, o.Url))))
                .Where(link => link.Url is not null)
                .Select(link => new AlsoCoveredLink(link.Source, link.Title, link.Url!)),
        ];
    }

    private static PickWeight Weight(string weight) => weight switch
    {
        "high" => PickWeight.High,
        "med" => PickWeight.Med,
        "low" => PickWeight.Low,
        PickValidator.Exceptional => PickWeight.Exceptional,
        _ => throw new InvalidOperationException("The validator returned an unknown weight."),
    };

    private async Task FinishAsync(
        WorkClaim claim, Digest digest, Built built, long started, CancellationToken stopping)
    {
        digest.Status = built.Status;
        digest.ErrorKind = built.ErrorKind;
        digest.FinishedAt = time.GetUtcNow();
        DigestStore.SetUsage(digest, _calls?.Usages ?? [], _model);

        if (!await store.FinishAsync(
                claim, digest, built.Picks ?? [], built.Items ?? [], built.Rejections ?? [], stopping))
        {
            logger.LeaseLost(digest.Id);
            return;
        }

        if (built.Status == DigestStatus.Skipped)
        {
            logger.Skipped(digest.Id, built.ErrorKind!);
        }
        else if (built.Status == DigestStatus.Failed)
        {
            logger.Failed(digest.Id, built.ErrorKind!);
        }

        var (status, picks) = (built.Status.ToString(), built.Picks?.Count ?? 0);
        var elapsedMs = (long)time.GetElapsedTime(started).TotalMilliseconds;
        logger.Finished(
            digest.Id, status, built.ErrorKind, digest.ItemsConsidered, picks, built.Rounds,
            digest.InputTokens, digest.OutputTokens, digest.CostUsd, elapsedMs);
    }

    private void LogRounds(long digestId, RankingOutcome outcome)
    {
        for (var i = 0; i < outcome.Rounds.Count; i++)
        {
            var round = outcome.Rounds[i];
            if (i > 0)
            {
                // A repair round is made for the rejections of the round before it that won.
                var before = outcome.Rounds.Take(i).Last(r => r.Result is not null).Result!.Rejections;
                var rejected = Counts(before.Select(r => r.Kind));
                logger.RepairRound(digestId, round.Round, rejected);
                if (round.Error is { } error)
                {
                    logger.RepairStopped(digestId, round.Round, error);
                }
            }

            if (round.Result is { Warnings.Count: > 0 } result)
            {
                var warnings = Counts(result.Warnings.Select(w => w.Kind));
                logger.WarningsSkipped(digestId, warnings);
            }
        }
    }

    private static string Counts(IEnumerable<string> kinds) =>
        string.Join(' ', kinds.GroupBy(k => k).Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Key}={g.Count()}")));

    private void Crashed(long digestId, Exception ex)
    {
        var failure = ex.InnerException is null ? ex.GetType().Name : $"{ex.GetType().Name} ({ex.InnerException.GetType().Name})";
        var stack = ex.InnerException?.StackTrace + ex.StackTrace;
        logger.RunCrashed(digestId, failure, stack);
    }
}
