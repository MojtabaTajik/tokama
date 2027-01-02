using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;
using Tokama.Shared.Web;
using Tokama.Shared.Web.Components.Favicon;

namespace Tokama.Features.DigestPage;

/// <summary>
/// Every read of the page.
/// </summary>
internal static class TodayQuery
{
    /// <summary>An unpicked item with this score or more was close to being picked.</summary>
    public const int CloseMissScore = 4;

    /// <summary>How long a Run now that no worker has taken still reads as "ranking now". The worker polls every minute.</summary>
    public static readonly TimeSpan QueuedFor = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan _earlierReach = TimeSpan.FromDays(14);
    private const int _earlierMax = 30;
    private const int _readMax = 100;

    /// <summary>How many <c>chip--topic-N</c> there are. A seventh topic gets the first one's colour.</summary>
    private const int _topicColours = 6;

    public static async Task<TodayView> LoadAsync(TokamaDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(ct);
        var clock = new DigestClock(schedule?.TimeZone, now);
        var runs = db.Digests.AsNoTracking()
            .OrderByDescending(d => d.StartedAt).ThenByDescending(d => d.Id);
        var latest = await runs.FirstOrDefaultAsync(ct);

        var waiting = schedule?.RunNowAt < now - QueuedFor;
        if (schedule?.RunNowAt >= now - QueuedFor
            || (latest is { Status: DigestStatus.Running } && latest.StartedAt >= now - Schedule.RunLease))
        {
            return new TodayView { State = TodayState.Running, Copy = RunningCopy() };
        }

        var setup = await SetupState.ReadAsync(db, ct);
        // A digest that cannot come is not announced: while something a run needs is missing, the page names no time.
        // A model that is gone fails every run until the key is saved again, though the key itself stays valid.
        var stuck = latest?.ErrorKind == AiErrorKinds.ModelUnavailable && await CauseGoneAsync(db, latest, setup, ct) is null;
        var due = !stuck && Missing(setup, _theRunsOwn) is null ? schedule?.NextDueAt : null;
        var nextRun = due is { } at ? clock.NextRun(at) : null;

        // Only an ok run makes a digest. A later run that made none is news above that digest, not a page of its own.
        var shown = latest is null or { Status: DigestStatus.Ok }
            ? latest
            : await runs.Where(d => d.Status == DigestStatus.Ok).FirstOrDefaultAsync(ct);

        // The schedule runs from setup on, so a reader who is still setting up has runs that only say what is missing.
        if (latest is null || (shown is null && latest.ErrorKind is "no_key" or "no_feeds" or "no_interests"))
        {
            var copy = Missing(setup, _beforeTheFirstDigest) ?? FirstCopy(nextRun, clock.Zone);
            return new TodayView { State = TodayState.NoDigest, Copy = copy, RunNowWaiting = waiting };
        }

        if (shown is null)
        {
            return new TodayView
            {
                State = latest.Status == DigestStatus.Skipped ? TodayState.Skipped : TodayState.Failed,
                Copy = (await RunCopyAsync(db, latest, shown, clock, setup, nextRun, ct)).Copy,
                Feeds = await FeedNoticeAsync(db, ct),
                RunNowWaiting = waiting,
            };
        }

        // After a good run too: what is missing now is said, and a run that could only be skipped is not offered.
        var notice = shown.Id != latest.Id ? await RunCopyAsync(db, latest, shown, clock, setup, nextRun, ct)
            : Missing(setup, _theRunsOwn) is { } missing ? new RunNotice("warn", missing) : null;

        var picks = await PicksAsync(db, shown, clock, ct);
        var state = picks.Count > 0 ? TodayState.Picks : TodayState.NoPicks;

        var feeds = 0;
        NotPickedList? notPicked = null;
        // Fewer rows than were sent means pruning took some: the list and the feed count would be wrong.
        var sent = db.DigestItems.Where(i => i.DigestId == shown.Id);
        if (await sent.CountAsync(ct) >= shown.ItemsConsidered)
        {
            feeds = await sent.Join(db.Items, s => s.ItemId, i => i.Id, (_, i) => i.FeedId).Distinct().CountAsync(ct);
            notPicked = await NotPickedAsync(db, shown.Id, ct);
        }

        var earlier = await EarlierAsync(db, shown.Id, now, clock, ct);
        var read = await ReadAsync(db, ct);
        var icons = await IconsAsync(
            db, [.. picks.Select(p => p.PickId), .. earlier.Select(e => e.Pick.PickId), .. read.Select(r => r.PickId)], ct);
        picks = [.. picks.Select(p => p with { IconSrc = icons.GetValueOrDefault(p.PickId) })];
        earlier = [.. earlier.Select(e => e with { Pick = e.Pick with { IconSrc = icons.GetValueOrDefault(e.Pick.PickId) } })];
        read = [.. read.Select(r => r with { IconSrc = icons.GetValueOrDefault(r.PickId) })];
        var leftOut = shown.ItemsDropped > 0
            ? new LeftOut(shown.ItemsInWindow, shown.ItemsConsidered, shown.ItemsDropped)
            : null;
        var finished = shown.FinishedAt ?? shown.StartedAt;
        var today = clock.IsToday(finished);
        // Another digest still comes today, so this one does not close the day.
        var nextToday = due is { } next && next > now && clock.IsToday(next);
        var end = !today ? "That’s everything in this digest." : nextToday ? "That’s everything for now." : "That’s everything for today.";

        return new TodayView
        {
            State = state,
            RunNotice = notice,
            Head = new DigestHead(
                clock.Date(finished),
                clock.Clock(finished),
                state == TodayState.Picks && !string.IsNullOrWhiteSpace(shown.Headline) ? shown.Headline : null,
                leftOut),
            // Under a notice the next run is already named there.
            Copy = state == TodayState.NoPicks
                ? NoPicksCopy(shown, today && !nextToday, feeds, notPicked is not null, notice is null ? nextRun : null)
                : null,
            Feeds = await FeedNoticeAsync(db, ct),
            Rail = Rail(state, shown.Tabs, picks, earlier.Count, read.Count, notPicked is not null, clock.Day(finished)),
            Picks = picks,
            Earlier = earlier,
            Read = read,
            NotPicked = notPicked,
            Summary = state == TodayState.Picks
                ? ReadSentence.Summary(shown.ItemsInWindow, shown.ItemsConsidered, shown.ItemsDropped, feeds, picks.Count)
                : null,
            EndSentence = nextRun is null ? end : $"{end} Next digest: {nextRun}.",
            RunNowSince = shown.FinishedAt is { } done ? clock.Since(done) : null,
            RunNowWaiting = waiting,
        };
    }

    private static async Task<IReadOnlyList<PickCard>> PicksAsync(
        TokamaDbContext db, Digest digest, DigestClock clock, CancellationToken ct)
    {
        var picks = await db.Picks.AsNoTracking()
            .Where(p => p.DigestId == digest.Id)
            .OrderBy(p => p.Rank)
            .ToListAsync(ct);
        var ids = picks.ConvertAll(p => p.Id);
        var states = await db.PickStates.AsNoTracking()
            .Where(s => ids.Contains(s.PickId))
            .ToDictionaryAsync(s => s.PickId, ct);

        return [.. picks.Select(p => CardOf(p, digest, states.GetValueOrDefault(p.Id), clock))];
    }

    private static PickCard CardOf(Pick pick, Digest digest, PickState? state, DigestClock clock) => new(
        pick.Id,
        pick.Tab,
        TopicOf(digest, pick),
        pick.IsUrgent,
        pick.IsUpdate,
        pick.Title,
        WebLink.Href(pick.Url),
        pick.SourceTitle,
        pick.PublishedAt,
        clock.Published(pick.PublishedAt),
        TextOf(pick),
        state?.Rating,
        state?.Reason,
        state?.ReadAt is not null);

    private static async Task<IReadOnlyList<EarlierRow>> EarlierAsync(
        TokamaDbContext db, long shownId, DateTimeOffset now, DigestClock clock, CancellationToken ct)
    {
        var since = now - _earlierReach;
        var rows = await (
            from pick in db.Picks.AsNoTracking()
            join digest in db.Digests on pick.DigestId equals digest.Id
            where digest.Id != shownId
                && digest.StartedAt >= since
                && !db.PickStates.Any(s => s.PickId == pick.Id && (s.ReadAt != null || s.Rating != null))
            orderby digest.StartedAt descending, digest.Id descending, pick.Rank
            select pick)
            .Take(_earlierMax)
            .ToListAsync(ct);

        // Each row is named by its own digest's headings: the reader may have renamed one since.
        var digestIds = rows.Select(r => r.DigestId).Distinct().ToList();
        var digests = await db.Digests.AsNoTracking().Where(d => digestIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        return [.. rows.Select(r => new EarlierRow(
            CardOf(r, digests[r.DigestId], null, clock), clock.Day(digests[r.DigestId].StartedAt)))];
    }

    private static async Task<IReadOnlyList<ReadRow>> ReadAsync(TokamaDbContext db, CancellationToken ct)
    {
        var rows = await (
            from pick in db.Picks
            join digest in db.Digests on pick.DigestId equals digest.Id
            join state in db.PickStates on pick.Id equals state.PickId
            where state.ReadAt != null || state.Rating != null
            orderby digest.StartedAt descending, digest.Id descending, pick.Rank
            select new { pick.Id, pick.Title, pick.Url, pick.SourceTitle, state.Rating, state.Reason })
            .Take(_readMax)
            .ToListAsync(ct);

        return [.. rows.Select(r => new ReadRow(
            r.Id, r.Title, WebLink.Href(r.Url), r.SourceTitle,
            r.Rating switch
            {
                PickRating.WorthIt => "Worth it",
                PickRating.NotInterested => r.Reason is { } reason ? "Not interested · " + Reason(reason) : "Not interested",
                _ => "Read",
            },
            r.Rating == PickRating.WorthIt))];
    }

    /// <summary>
    /// The icon address of each pick's feed, where one is stored. A pick whose article was pruned has no feed any more.
    /// </summary>
    private static async Task<Dictionary<long, string?>> IconsAsync(TokamaDbContext db, long[] pickIds, CancellationToken ct)
    {
        var icons = await (
            from pick in db.Picks
            where pickIds.Contains(pick.Id)
            join item in db.Items on pick.ItemId equals (long?)item.Id
            join icon in db.FeedIcons on item.FeedId equals icon.FeedId
            where icon.Version != null
            select new { PickId = pick.Id, icon.FeedId, icon.Version })
            .ToListAsync(ct);
        return icons.ToDictionary(i => i.PickId, i => FaviconAddress.Of(i.FeedId, i.Version));
    }

    /// <summary>What the model saw and did not pick, best first. Null when there is nothing.</summary>
    private static async Task<NotPickedList?> NotPickedAsync(TokamaDbContext db, long digestId, CancellationToken ct)
    {
        // What has no score comes last. Newest first is first_seen_at, then the lowest id (a fetch inserts a fetch's
        // entries newest first).
        var rows = await (
            from sent in db.DigestItems
            join item in db.Items on sent.ItemId equals item.Id
            join feed in db.Feeds on item.FeedId equals feed.Id
            where sent.DigestId == digestId
                && !db.Picks.Any(p => p.DigestId == digestId && p.ItemId == item.Id)
            orderby sent.Score == null, sent.Score descending, item.FirstSeenAt descending, item.Id
            select new
            {
                item.Id,
                item.Title,
                item.Url,
                Source = feed.Title,
                sent.Score,
                Missed = db.MissedPicks.Any(m => m.DigestId == digestId && m.ItemId == item.Id),
            })
            .ToListAsync(ct);

        // An article that a pick names as another source is not one that was left out.
        var picks = await db.Picks.AsNoTracking().Where(p => p.DigestId == digestId).ToListAsync(ct);
        var named = picks.SelectMany(p => p.AlsoCovered).Select(a => a.Url).ToHashSet(StringComparer.Ordinal);
        rows.RemoveAll(r => r.Url is not null && named.Contains(r.Url));
        if (rows.Count == 0)
        {
            return null;
        }

        var all = rows.ConvertAll(r => (
            Close: r.Score >= CloseMissScore,
            Row: new MissRow(r.Id, r.Title, WebLink.Href(r.Url), string.IsNullOrWhiteSpace(r.Source) ? null : r.Source, r.Missed)));
        return new NotPickedList(digestId, [.. all.Where(r => r.Close).Select(r => r.Row)], [.. all.Where(r => !r.Close).Select(r => r.Row)]);
    }

    /// <summary>The followed feeds that bring nothing at the moment.</summary>
    private static async Task<FeedNotice?> FeedNoticeAsync(TokamaDbContext db, CancellationToken ct)
    {
        var broken = await db.Feeds.AsNoTracking()
            .Where(f => (f.Status == FeedStatus.Failing || f.Status == FeedStatus.Gone)
                && db.Subscriptions.Any(s => s.FeedId == f.Id))
            .Select(f => new { f.Title, f.Url })
            .ToListAsync(ct);

        return broken switch
        {
            [] => null,
            [var one] => new FeedNotice(1, !string.IsNullOrWhiteSpace(one.Title) ? one.Title : Host(one.Url) ?? one.Url),
            _ => new FeedNotice(broken.Count, null),
        };
    }

    private static List<RailTab> Rail(
        TodayState state, IReadOnlyList<DigestTab> snapshot, IReadOnlyList<PickCard> picks, int earlier, int read, bool notPicked,
        string day)
    {
        List<RailTab> tabs =
        [
            new(TabKeys.All, state == TodayState.Picks ? "All" : day),
        ];

        var topics = TabKeys.Usable(snapshot);
        if (state == TodayState.Picks && topics.Count >= 2)
        {
            tabs.AddRange(topics.Select(t => new RailTab(t.Key, t.Label, Empty: !picks.Any(p => p.TabKey == t.Key))));
        }

        if (earlier > 0)
        {
            tabs.Add(new(TabKeys.Earlier, "Earlier", earlier, Section: true));
        }

        if (read > 0)
        {
            tabs.Add(new(TabKeys.Read, "Read", Section: true));
        }

        if (notPicked)
        {
            tabs.Add(new(TabKeys.NotPicked, "Not picked", Section: true));
        }

        return tabs.Count < 2 ? [] : tabs;
    }

    private enum Need
    {
        Feeds,
        Interests,
        Key,
    }

    /// <summary>The order in which a run looks for what it needs.</summary>
    private static readonly Need[] _theRunsOwn = [Need.Key, Need.Interests, Need.Feeds];

    /// <summary>The order of onboarding, for a reader with no digest yet: the easy things first, the key last.</summary>
    private static readonly Need[] _beforeTheFirstDigest = [Need.Feeds, Need.Interests, Need.Key];

    private static StateCopy RunningCopy() => new(
        "Ranking your feeds now",
        "This usually takes a minute or two. The page checks again by itself, so you can leave it open.");

    private static StateCopy FirstCopy(string? nextRun, string zone) => new(
        nextRun is null ? "No digest yet" : "Your first digest arrives",
        "Tokama will read what’s new in your feeds, rank it against your interests and put the picks on this page. " +
        "Each pick says why it matters to you and quotes the article." +
        (nextRun is null ? "" : $" Times are in {zone}."),
        new StateAction("Run one now"),
        nextRun is null ? null : new StateLink("Change the time", "/settings/schedule"),
        nextRun);

    private static StateCopy NoPicksCopy(Digest shown, bool today, int feeds, bool leftOutList, string? nextRun) => new(
        today ? "Nothing made the cut today" : "Nothing made the cut",
        Then(
            ReadSentence.Read(shown.ItemsInWindow, shown.ItemsConsidered, shown.ItemsDropped, feeds)
                + ". None matched your interests well enough to be worth your time.",
            "Next digest: ", nextRun),
        leftOutList ? new StateAction("See what was left out", "#" + TabKeys.NotPicked) : null,
        new StateLink("Edit your interests", "/interests"));

    private static async Task<StateCopy> SkippedCopyAsync(
        TokamaDbContext db, Digest latest, Digest? previous, DigestClock clock, string? nextRun, CancellationToken ct)
    {
        var copy = StateCopies.For(latest.ErrorKind);
        var text = copy.Text;
        if (latest.ErrorKind == "no_new_items")
        {
            var feeds = await db.Subscriptions.CountAsync(ct);
            var (checkedFeeds, none) = feeds switch
            {
                1 => ("your feed", "It hasn’t"),
                > 1 => ($"your {ReadSentence.Count(feeds, "feed")}", "None has"),
                _ => ("your feeds", "None has"),
            };
            text = $"Tokama checked {checkedFeeds} at {clock.CheckedAt(latest.FinishedAt ?? latest.StartedAt)}. " +
                (previous is not null
                    ? $"{none} published anything since {clock.EarlierDigest(previous.FinishedAt ?? previous.StartedAt)}."
                    : $"{none} published anything in the last day.");
        }

        return copy with { Text = Then(text, "Next digest: ", nextRun) };
    }

    /// <summary>The words for a run that made no digest. A run still running here has outlived its lease.</summary>
    private static async Task<RunNotice> RunCopyAsync(
        TokamaDbContext db, Digest run, Digest? previous, DigestClock clock, SetupState setup, string? nextRun, CancellationToken ct)
    {
        // A refused key stays saved, so the next run's "no_key" must not say that none is.
        if (run.ErrorKind == "no_key" && setup.Key == ApiKeyStatus.Invalid)
        {
            return new RunNotice("warn", StateCopies.RefusedKey(setup.KeyReason));
        }

        if (await CauseGoneAsync(db, run, setup, ct) is { } gone)
        {
            if (Missing(setup, _theRunsOwn) is { } missing)
            {
                return new RunNotice("warn", missing);
            }

            var ready = new StateCopy(
                "Ready for your next digest", Then(gone, "Next digest: ", nextRun), new StateAction("Run one now"));
            return new RunNotice("info", ready);
        }

        if (run.Status == DigestStatus.Skipped)
        {
            var harmless = run.ErrorKind is "no_new_items" or "run_limit";
            // What is missing now matters more than a run that had nothing to do, and a new run could only be skipped.
            if (harmless && Missing(setup, _theRunsOwn) is { } missing)
            {
                return new RunNotice("warn", missing);
            }

            var skipped = await SkippedCopyAsync(db, run, previous, clock, nextRun, ct);
            return new RunNotice(harmless ? "info" : "warn", skipped);
        }

        var copy = StateCopies.For(run.Status == DigestStatus.Running ? "abandoned" : run.ErrorKind);
        var digest = clock.EarlierDigest(run.FinishedAt ?? run.StartedAt);
        return new RunNotice("warn", copy with
        {
            Title = $"{char.ToUpperInvariant(digest[0])}{digest[1..]} didn’t work",
            // Nothing is ranked after a refused key until it is saved again, so no run is promised.
            Text = run.ErrorKind is "key_invalid" or "key_unreadable" or "model_unavailable" ? copy.Text : Then(copy.Text, "Tokama tries again ", nextRun),
        });
    }

    /// <summary>
    /// What to say when the reader has since removed the cause of the run's error: the old words would no longer be
    /// true. Null while the cause holds, and for every kind a reader cannot remove.
    /// </summary>
    private static async Task<string?> CauseGoneAsync(TokamaDbContext db, Digest run, SetupState setup, CancellationToken ct) =>
        run.ErrorKind switch
        {
            var kind when ReplacedKeyRuns.IsKeyKind(kind) =>
                await db.WithReplacedKey().AnyAsync(d => d.Id == run.Id, ct) ? "Your API key is saved." : null,
            "no_feeds" => setup.HasFeeds ? "You follow feeds now." : null,
            "no_interests" => setup.HasInterests ? "Your interests are saved." : null,
            _ => null,
        };

    /// <summary>The copy for the first thing in <paramref name="order"/> that a run needs and the reader does not have.</summary>
    private static StateCopy? Missing(SetupState setup, Need[] order) => order
        .Select(need => need switch
        {
            Need.Key => setup.Key switch
            {
                null => StateCopies.For("no_key"),
                ApiKeyStatus.Invalid => StateCopies.RefusedKey(setup.KeyReason),
                _ => null,
            },
            Need.Interests => setup.HasInterests ? null : StateCopies.For("no_interests"),
            _ => setup.HasFeeds ? null : StateCopies.For("no_feeds"),
        })
        .FirstOrDefault(copy => copy is not null);

    private static string Then(string text, string lead, string? nextRun) =>
        nextRun is null ? text : $"{text} {lead}{nextRun}.";

    /// <summary>A topic's colour is its place in the digest. What is outside the reader's interests has no topic, so it is grey.</summary>
    private static TopicTag? TopicOf(Digest digest, Pick pick)
    {
        var place = digest.Tabs.FindIndex(t => t.Key == pick.Tab);
        return place < 0
            ? null
            : new TopicTag(digest.Tabs[place].Label, pick.Weight == PickWeight.Exceptional ? 0 : (place % _topicColours) + 1);
    }

    private static string Weight(PickWeight weight) => weight switch
    {
        PickWeight.High => "high",
        PickWeight.Med => "med",
        _ => "low",
    };

    private static string Reason(RatingReason reason) => reason switch
    {
        RatingReason.OffTopic => "Off-topic",
        RatingReason.Shallow => "Shallow",
        RatingReason.Duplicate => "Duplicate",
        _ => "Already knew",
    };

    private static PickText TextOf(Pick pick) => new(
        pick.Summary,
        pick.Why,
        [.. pick.Evidence.Select(QuoteMarks.Unquoted)],
        pick.Weight == PickWeight.Exceptional ? null : $"{pick.Rule} · {Weight(pick.Weight)}",
        [.. pick.AlsoCovered.Select(Also).OfType<AlsoLink>()]);

    private static AlsoLink? Also(AlsoCoveredLink link)
    {
        var source = string.IsNullOrWhiteSpace(link.Source) ? null : link.Source;
        var title = !string.IsNullOrWhiteSpace(link.Title) ? link.Title : Host(link.Url) ?? source;
        return title is null ? null : new AlsoLink(source, title, WebLink.Href(link.Url));
    }

    /// <summary>The host of a web address. .NET drops some invisible characters, and what is left may not parse.</summary>
    internal static string? Host(string url) =>
        Uri.TryCreate(WebLink.Href(url), UriKind.Absolute, out var uri) ? uri.Host : null;
}
