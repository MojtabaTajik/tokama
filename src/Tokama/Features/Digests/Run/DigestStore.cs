using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Features.Digests.Ranking;
using Tokama.Features.Digests.Validation;
using Tokama.Features.Digests.Window;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Interests;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Text;

namespace Tokama.Features.Digests.Run;

/// <summary>A started run: its row and the schedule it was claimed from. A row that is not <c>running</c> is final.</summary>
internal sealed record StartedRun(Digest Digest, Schedule Schedule);

/// <summary>An item as it is sent, with what a pick of it keeps and the model never sees.</summary>
/// <param name="Copies">The other sources of the same story that code found and did not send.</param>
internal sealed record SentItem(
    long Id, string? Url, DateTimeOffset PublishedAt, RankingItem Ranking, IReadOnlyList<SourceLink> Copies);

/// <summary>Another article on the story of a pick. <paramref name="Url"/> is null when the feed gave none.</summary>
internal sealed record SourceLink(string Source, string Title, string? Url);

/// <summary>The candidates of one digest.</summary>
/// <param name="NotRead">Items of the window beyond a feed's limit: not read, but counted as in the window.</param>
internal sealed record WindowRead(List<WindowCandidate> Items, int NotRead);

/// <summary>Every query and write of a digest run. Each one that changes a run is checked against the claim's lease.</summary>
internal sealed class DigestStore(TokamaDbContext db, TimeProvider time, ILogger<DigestStore> logger)
{
    private const int _recentDays = 7;
    private const int _namedDays = 14; // how long an address that a pick names stays out
    private static readonly TimeSpan _sameTitle = TimeSpan.FromHours(48); // publications this close can be one event
    private const int _recentPicks = 120;
    private const int _recentSummaryChars = 120; // enough to tell two events with alike titles apart
    private const int _dislikedDays = 30;
    private const int _dislikedPicks = 30;
    private const int _feedbackTitleChars = 150;
    private const int _feedbackTextChars = 200;
    private const int _likedDays = 30;
    private const int _likedTitles = 30;
    private const int _keptForSaves = 10;
    private const int _titleChars = 300;
    private const int _authorChars = 100;

    // A run that stops on one of these only says that the reader has not finished setup.
    private static readonly string[] _setupKinds =
        [AiErrorKinds.NoKey, DigestErrorKinds.NoInterests, DigestErrorKinds.NoFeeds];

    private static readonly TimeSpan _firstWindow = TimeSpan.FromHours(26);
    private static readonly TimeSpan _overlap = TimeSpan.FromHours(2);
    private static readonly TimeSpan _maxWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan _maxAgeWhenSeen = TimeSpan.FromDays(7);
    private static readonly TimeSpan _brokenScheduleDelay = TimeSpan.FromHours(24);

    /// <summary>
    /// Marks what an earlier claim left behind as abandoned and inserts this run's row. Null when the lease is already
    /// lost. After two abandoned runs in a row, or at the <see cref="Digests.RunLimit"/> of the day, the new row is final
    /// and the schedule advances.
    /// </summary>
    public async Task<StartedRun?> StartAsync(WorkClaim claim, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await ClaimedScheduleAsync(claim, ct) is not { } schedule)
        {
            return null;
        }

        await db.Digests
            .Where(d => d.Status == DigestStatus.Running)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(d => d.Status, DigestStatus.Failed)
                    .SetProperty(d => d.ErrorKind, AiErrorKinds.Abandoned)
                    .SetProperty(d => d.FinishedAt, now),
                ct);
        var lastTwo = await db.Digests
            .OrderByDescending(d => d.StartedAt).ThenByDescending(d => d.Id)
            .Select(d => d.ErrorKind)
            .Take(2)
            .ToListAsync(ct);
        var stopped = lastTwo.Count == 2 && lastTwo.TrueForAll(kind => kind == AiErrorKinds.Abandoned);

        // The request is taken at the start, even when the run then fails or is skipped.
        var trigger = schedule.RunNowAt is null ? DigestTrigger.Schedule : DigestTrigger.Manual;
        await db.Schedules
            .Where(s => s.Id == claim.Id && s.LockedUntil == claim.LeaseUntil)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RunNowAt, (DateTimeOffset?)null), ct);

        var digest = new Digest
        {
            Status = DigestStatus.Running,
            Trigger = trigger,
            StartedAt = now,
            WindowStart = now,
            WindowEnd = now,
        };
        if (stopped)
        {
            digest.Status = DigestStatus.Failed;
            digest.ErrorKind = DigestErrorKinds.StoppedAfterAbandoned;
            digest.FinishedAt = now;
        }
        else if (await RunLimit.FreeAtAsync(RunLimit.Counted(db, now), Digest.RunsPerDay, ct) is not null)
        {
            // Skipped moves no window: the next good digest reaches back to the last one, over these items too.
            digest.Status = DigestStatus.Skipped;
            digest.ErrorKind = DigestErrorKinds.RunLimit;
            digest.FinishedAt = now;
        }
        else
        {
            digest.WindowStart = await WindowStartAsync(now, ct);
        }

        db.Digests.Add(digest);
        await db.SaveChangesAsync(ct);
        if (digest.Status != DigestStatus.Running)
        {
            await AdvanceAsync(claim, schedule, digest.Id, ct);
        }

        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return new StartedRun(digest, schedule);
    }

    public Task<string?> InterestsAsync(CancellationToken ct) => db.CurrentInterestsAsync(ct);

    public Task<bool> HasFeedsAsync(CancellationToken ct) => db.Subscriptions.AnyAsync(ct);

    /// <summary>
    /// The items of the window to choose from: no backlog, nothing an earlier digest sent to the model, and no other
    /// copy of an address it picked or lately named as a source of a pick (an aggregator), and no article under the title of a
    /// recent pick from another feed, published within two days of it. Of each feed only the newest <paramref name="perFeed"/>, so that a loud feed pushes out no other one and the read is bounded by
    /// <c>Feeds:Max</c> x <paramref name="perFeed"/> rows (200 x 50). Only the start of each text is read.
    /// </summary>
    public async Task<WindowRead> CandidatesAsync(Digest digest, int minJudgeableChars, int perFeed, CancellationToken ct)
    {
        var (start, end) = (digest.WindowStart, digest.WindowEnd);

        // In the window, no backlog (already old when Tokama first saw it), not sent by an earlier digest, no
        // address it already picked. The age is the one condition LINQ cannot write for every database.
        var picked =
            from pick in db.Picks
            join item in db.Items on pick.ItemId equals (long?)item.Id
            where item.CanonicalUrl != null
            select item.CanonicalUrl;
        // Stored as the feed wrote them, so each is brought to the form that items are compared by. Nothing limits how many
        // there are, so they go to the database as one parameter and not one each.
        var namedSince = digest.WindowEnd.AddDays(-_namedDays);
        var named = await (
            from pick in db.Picks
            join earlier in db.Digests on pick.DigestId equals earlier.Id
            where earlier.StartedAt >= namedSince
            select pick.AlsoCovered)
            .ToListAsync(ct);
        var alsoPicked = named.SelectMany(links => links).Select(link => ItemUrl.CanonicalOf(link.Url)).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToList();
        var sent = db.DigestItems;
        var candidates = db.Items.FromSql($"SELECT * FROM items WHERE published_at >= first_seen_at - {_maxAgeWhenSeen}")
            .Where(i => i.FirstSeenAt >= start && i.FirstSeenAt < end
                && !sent.Any(s => s.ItemId == i.Id)
                && (i.CanonicalUrl == null || (!picked.Contains(i.CanonicalUrl) && !EF.Parameter(alsoPicked).Contains(i.CanonicalUrl))));

        // Feed by feed, through the index on its rows, so that only the newest of a loud one are read. Newest as
        // WindowSelector orders them.
        var feedIds = await db.Subscriptions.Select(s => s.FeedId).ToListAsync(ct);
        var prefix = 2 * minJudgeableChars;
        var rows = new List<(long Id, long FeedId, string Title, string? CanonicalUrl, DateTimeOffset PublishedAt, DateTimeOffset FirstSeenAt, string Prefix)>();
        var notRead = 0;
        foreach (var feedId in feedIds)
        {
            var ofFeed = candidates.Where(i => i.FeedId == feedId);
            var newest = await ofFeed.OrderByDescending(i => i.FirstSeenAt).ThenBy(i => i.Id).Take(perFeed)
                .Select(i => new { i.Id, i.Title, i.CanonicalUrl, i.PublishedAt, i.FirstSeenAt, Prefix = i.Text.Substring(0, prefix) })
                .ToListAsync(ct);
            rows.AddRange(newest.Select(i => (i.Id, feedId, i.Title, i.CanonicalUrl, i.PublishedAt, i.FirstSeenAt, i.Prefix)));

            // Only a feed at its limit can have rows that were not read.
            notRead += newest.Count == perFeed ? Math.Max(0, await ofFeed.CountAsync(ct) - perFeed) : 0;
        }

        var pickedTitles = await PickedTitlesAsync(digest, ct);
        return new WindowRead(
        [
            .. rows.Where(r => !RepeatsPick(r.Title, r.FeedId, Published(r.PublishedAt, r.FirstSeenAt))).Select(r => new WindowCandidate(
                r.Id, r.FeedId, r.Title, r.CanonicalUrl, r.FirstSeenAt,
                PlainText.Length(HtmlText.CleanText(r.Prefix, int.MaxValue)) >= minJudgeableChars)),
        ], notRead);

        // Another feed only, and published close to it: a column has the same title every week, and a general title
        // can name another event a few days later. The model decides where this does not.
        bool RepeatsPick(string title, long feedId, DateTimeOffset? published) =>
            pickedTitles[TitleKey(title)].Any(picked =>
                picked.FeedId != feedId && (picked.Published - published)?.Duration() <= _sameTitle);
    }

    // A feed that gives no time gets the time of the fetch for both.
    private static DateTimeOffset? Published(DateTimeOffset published, DateTimeOffset firstSeen) =>
        published == firstSeen ? null : published;

    /// <summary>
    /// The feed and the published time of each recent pick, by the title of the pick. A pick whose item is gone has no
    /// known feed and is left out, and a title too short to name a story is nobody's.
    /// </summary>
    private async Task<ILookup<string, (long FeedId, DateTimeOffset? Published)>> PickedTitlesAsync(Digest current, CancellationToken ct)
    {
        var since = current.WindowEnd.AddDays(-_recentDays);
        var picks = await (
            from pick in db.Picks
            join digest in db.Digests on pick.DigestId equals digest.Id
            join item in db.Items on pick.ItemId equals (long?)item.Id
            where digest.Status == DigestStatus.Ok && digest.StartedAt >= since
            select new { pick.Title, item.FeedId, item.PublishedAt, item.FirstSeenAt })
            .ToListAsync(ct);
        return picks.Select(p => (Key: TitleKey(p.Title), Pick: (p.FeedId, Published(p.PublishedAt, p.FirstSeenAt))))
            .Where(p => p.Key.Length > 0)
            .ToLookup(p => p.Key, p => p.Pick, StringComparer.Ordinal);
    }

    // As an item is sent, so that a long title and the pick made from it compare.
    private static string TitleKey(string title) => WindowSelector.TitleKey(HtmlText.CleanText(title, _titleChars));

    /// <summary>The selected items in send order, cut to the strings that go into the prompt.</summary>
    public async Task<List<SentItem>> ItemsAsync(WindowSelection selection, CancellationToken ct)
    {
        var ids = selection.Items.Select(i => i.Id).ToList();
        var copyIds = ids.SelectMany(id => selection.Copies.GetValueOrDefault(id, [])).ToList();
        var copies = await (
            from item in db.Items
            join feed in db.Feeds on item.FeedId equals feed.Id
            where copyIds.Contains(item.Id)
            select new { item.Id, Source = feed.Title, item.Title, item.Url })
            .ToDictionaryAsync(r => r.Id, ct);
        var prefix = Excerpt.Prefix(selection.ExcerptChars);
        var rows = await (
            from item in db.Items
            join feed in db.Feeds on item.FeedId equals feed.Id
            where ids.Contains(item.Id)
            select new
            {
                item.Id,
                Source = feed.Title,
                item.Title,
                item.Url,
                item.Author,
                item.PublishedAt,
                Prefix = item.Text.Substring(0, prefix),
            }).ToDictionaryAsync(r => r.Id, ct);

        var sent = new List<SentItem>(ids.Count);
        foreach (var id in ids)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                continue; // pruned since the first read
            }

            var author = HtmlText.CleanText(row.Author, _authorChars);
            sent.Add(new SentItem(row.Id, row.Url, row.PublishedAt, new RankingItem(
                row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                HtmlText.CleanText(row.Title, _titleChars),
                HtmlText.CleanText(row.Source, _titleChars),
                row.PublishedAt,
                Excerpt.Of(row.Prefix, selection.ExcerptChars),
                author.Length == 0 ? null : author),
            [
                .. selection.Copies.GetValueOrDefault(id, [])
                    .Where(copies.ContainsKey) // pruned since the first read
                    .Select(copy => copies[copy])
                    .Select(c => new SourceLink(
                        HtmlText.CleanText(c.Source, _titleChars), HtmlText.CleanText(c.Title, _titleChars), c.Url)),
            ]));
        }

        return sent;
    }

    /// <summary>What earlier digests picked, newest first, for the <c>recent_picks</c> block.</summary>
    public async Task<List<RecentPick>> RecentPicksAsync(Digest current, string timeZone, CancellationToken ct)
    {
        var digestId = current.Id;
        var since = current.StartedAt.AddDays(-_recentDays);
        var rows = await (
            from pick in db.Picks
            join digest in db.Digests on pick.DigestId equals digest.Id
            where pick.DigestId != digestId
                && digest.Status == DigestStatus.Ok && digest.StartedAt >= since
            orderby digest.StartedAt descending, pick.Rank
            select new { pick.DigestId, pick.Tab, pick.Url, pick.Title, pick.Summary })
            .Take(_recentPicks)
            .ToListAsync(ct);

        var ids = rows.Select(r => r.DigestId).Distinct().ToList();
        var digests = await db.Digests.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        return
        [
            .. rows.Select(r =>
            {
                var digest = digests[r.DigestId];
                return new RecentPick(
                    DateOnly.FromDateTime(ScheduleMath.ToLocal(timeZone, digest.StartedAt).DateTime),
                    digest.Tabs.FirstOrDefault(t => t.Key == r.Tab)?.Label ?? "Other",
                    Host(r.Url),
                    r.Title,
                    HtmlText.CleanText(r.Summary, _recentSummaryChars) is { Length: > 0 } summary ? summary : null);
            }),
        ];
    }

    /// <summary>Recent picks the reader found off topic or shallow, newest rating first.</summary>
    public async Task<List<NotInterestedPick>> NotInterestedAsync(Digest current, CancellationToken ct)
    {
        var since = current.StartedAt.AddDays(-_dislikedDays);
        var rows = await (
            from state in db.PickStates
            join pick in db.Picks on state.PickId equals pick.Id
            where pick.Title != ""
                && state.Rating == PickRating.NotInterested
                && (state.Reason == RatingReason.OffTopic || state.Reason == RatingReason.Shallow)
                && state.RatedAt >= since
            orderby state.RatedAt descending, pick.Id descending
            select new { pick.Title, state.Reason, pick.Summary })
            .Take(_dislikedPicks)
            .ToListAsync(ct);

        return
        [
            .. rows.Select(r => new NotInterestedPick(
                HtmlText.CleanText(r.Title, _feedbackTitleChars),
                r.Reason == RatingReason.OffTopic ? "off-topic" : "shallow",
                Short(r.Summary))),
        ];
    }

    /// <summary>
    /// What the reader lately marked "Worth it" (a pick) or "Should have picked" (an item), and the pages they saved,
    /// and the newest ratings and misses before the newest saves, of which some places are kept. A title that a "Not
    /// interested" rating of those days holds is left out, and a saved page whose title or address is rated or missed stands
    /// there as that, which says more: a saved page's title is its tab's, and often longer than the feed's. A saved or missed page that is one of <paramref name="items"/>, by its address or by its
    /// title, is left out too, so that it can't raise its own score. Only what holds now is read: an undo clears the rating
    /// or deletes the row, and a deleted save is gone. An archived one still counts.
    /// </summary>
    public async Task<List<LikedArticle>> LikedAsync(
        Digest current, IReadOnlyList<WindowCandidate> items, CancellationToken ct)
    {
        var since = current.StartedAt.AddDays(-_likedDays);
        var rated = await (
            from state in db.PickStates
            join pick in db.Picks on state.PickId equals pick.Id
            // The item gives the pick's address, and it can be pruned.
            from item in db.Items.Where(i => (long?)i.Id == pick.ItemId).DefaultIfEmpty()
            where state.Rating != null && state.RatedAt >= since
            select new { pick.Title, pick.Rule, pick.Summary, item.CanonicalUrl, state.Rating, At = state.RatedAt!.Value })
            .ToListAsync(ct);
        var missed = await (
            from miss in db.MissedPicks
            join item in db.Items on miss.ItemId equals item.Id
            where miss.CreatedAt >= since
            select new
            {
                item.Title,
                item.CanonicalUrl,
                Prefix = item.Text.Substring(0, 2 * _feedbackTextChars),
                At = miss.CreatedAt,
            })
            .ToListAsync(ct);
        var saved = await db.Saves
            .Where(s => s.SavedAt >= since)
            .OrderByDescending(s => s.SavedAt).ThenByDescending(s => s.Id)
            .Select(s => new
            {
                s.Title,
                s.Kind,
                s.Url,
                s.CanonicalUrl,
                At = s.SavedAt,
                Summary = db.SaveDigestNotes.Where(n => n.SaveId == s.Id)
                    .Select(n => n.Summary).FirstOrDefault(),
                Prefix = db.SaveTexts.Where(t => t.SaveId == s.Id)
                    .Select(t => t.Text.Substring(0, 2 * _feedbackTextChars)).FirstOrDefault(),
            })
            .ToListAsync(ct);

        // Titles are compared as they are sent, so that none can stand in both blocks.
        static string Title(string title) => HtmlText.CleanText(title, _feedbackTitleChars);
        var disliked = rated.Where(r => r.Rating == PickRating.NotInterested).Select(r => Title(r.Title)).ToHashSet();
        var urls = items.Select(i => i.CanonicalUrl).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var titles = items.Select(i => Title(i.Title)).ToHashSet();
        bool Ranked(string? url, string title) => (url is not null && urls.Contains(url)) || titles.Contains(Title(title));

        var marked = rated.Where(r => r.Rating == PickRating.WorthIt)
            // "exceptional" says that the pick matched no topic.
            .Select(r => (r.At, Article: new LikedArticle(
                Title(r.Title), r.Rule == PickValidator.Exceptional ? null : Short(r.Rule), Short(r.Summary))))
            .Concat(missed.Where(m => !Ranked(m.CanonicalUrl, m.Title))
                .Select(m => (m.At, Article: new LikedArticle(Title(m.Title), null, Short(m.Prefix)))))
            .ToList();
        var markedTitles = marked.Select(x => x.Article.Title).ToHashSet();
        var answered = rated.Select(r => r.CanonicalUrl).Concat(missed.Select(m => m.CanonicalUrl))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);

        List<LikedArticle> Listed(IEnumerable<(DateTimeOffset At, LikedArticle Article)> entries) =>
        [
            .. entries.OrderByDescending(x => x.At)
                .Select(x => x.Article)
                .Where(a => a.Title.Length > 0 && !disliked.Contains(a.Title))
                .DistinctBy(a => a.Title),
        ];
        var ratings = Listed(marked);
        // Without a note's summary the first lines; a save whose text is gone has its title only.
        // An episode's canonical address is its sound's; a ranked or answered article is known by the page's.
        var saves = Listed(saved
            .Where(s =>
            {
                var page = s.Kind == SaveKind.Episode ? ItemUrl.Canonical(new Uri(s.Url))! : s.CanonicalUrl;
                return !Ranked(page, s.Title) && !answered.Contains(page);
            })
            .Select(s => (s.At, Article: new LikedArticle(Title(s.Title), null, Short(s.Summary ?? s.Prefix ?? ""))))
            .Where(x => !markedTitles.Contains(x.Article.Title)));
        List<LikedArticle> first = [.. ratings.Take(_likedTitles - Math.Min(_keptForSaves, saves.Count))];
        return [.. first, .. saves.Take(_likedTitles - first.Count)];
    }

    private static string? Short(string text) =>
        HtmlText.CleanText(text, _feedbackTextChars) is { Length: > 0 } cleaned ? cleaned : null;

    /// <summary>The token sums and the cost of the answered calls. <paramref name="model"/> is null only with no calls.</summary>
    public static void SetUsage(Digest digest, IReadOnlyList<AiUsage> usages, AiModel? model)
    {
        digest.InputTokens = usages.Sum(u => u.InputTokens);
        digest.OutputTokens = usages.Sum(u => u.OutputTokens);
        digest.CacheReadTokens = usages.Sum(u => u.CacheReadTokens);
        digest.CacheWriteTokens = usages.Sum(u => u.CacheWriteTokens);
        // One call at a time: the price tier follows each call's own prompt size.
        digest.CostUsd = usages.Sum(u => AiCost.Calculate(model!, u));
    }

    /// <summary>
    /// Writes what the answered calls cost so far to the run's own row, so a run that is cut off keeps it. Never fails
    /// the run: <see cref="FinishAsync"/> writes the final numbers anyway. Not cancelled: the calls are already billed.
    /// </summary>
    public async Task SaveUsageAsync(Digest digest, IReadOnlyList<AiUsage> usages, AiModel? model)
    {
        SetUsage(digest, usages, model);
        try
        {
            // Another claim marks an abandoned row, and it is not written after that.
            await db.Digests
                .Where(d => d.Id == digest.Id && d.Status == DigestStatus.Running)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(d => d.InputTokens, digest.InputTokens)
                        .SetProperty(d => d.OutputTokens, digest.OutputTokens)
                        .SetProperty(d => d.CacheReadTokens, digest.CacheReadTokens)
                        .SetProperty(d => d.CacheWriteTokens, digest.CacheWriteTokens)
                        .SetProperty(d => d.CostUsd, digest.CostUsd),
                    CancellationToken.None);
        }
#pragma warning disable CA1031 // Whatever failed, the run and its paid answer go on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var failure = ex.GetType().Name;
            logger.UsageNotSaved(digest.Id, failure);
        }
    }

    /// <summary>
    /// Saves the finished run and advances its schedule, in one transaction. False, and nothing written, when the lease
    /// is lost: another claim may own the schedule now.
    /// </summary>
    public async Task<bool> FinishAsync(
        WorkClaim claim,
        Digest digest,
        IReadOnlyList<Pick> picks,
        IReadOnlyList<DigestItem> items,
        IReadOnlyList<DigestRejection> rejections,
        CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await ClaimedScheduleAsync(claim, ct) is not { } schedule)
        {
            return false;
        }

        db.Digests.Update(digest);
        db.Picks.AddRange(picks);
        db.DigestItems.AddRange(items);
        db.DigestRejections.AddRange(rejections);
        await db.SaveChangesAsync(ct);
        if (digest.Status == DigestStatus.Skipped && _setupKinds.Contains(digest.ErrorKind))
        {
            await DeleteEarlierSetupSkipsAsync(digest, ct);
        }

        await AdvanceAsync(claim, schedule, digest.Id, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// An account that is never finished is claimed at every slot, so it keeps only its newest setup skip. A row
    /// that an email waits on or was sent for stays: deleting it would delete that record too, and the email could be
    /// sent again. A failed or cancelled email holds back no other, so its row goes.
    /// </summary>
    private Task<int> DeleteEarlierSetupSkipsAsync(Digest newest, CancellationToken ct) =>
        db.Digests
            .Where(d => d.Id != newest.Id && d.Status == DigestStatus.Skipped
                && _setupKinds.Contains(d.ErrorKind!)
                && !db.Notifications.Any(n => n.DigestId == d.Id
                    && (n.Status == NotificationStatus.Pending || n.Status == NotificationStatus.Sent)))
            .ExecuteDeleteAsync(ct);

    /// <summary>The claimed row; null when the lease is no longer this run's. Read in the caller's transaction.</summary>
    private Task<Schedule?> ClaimedScheduleAsync(WorkClaim claim, CancellationToken ct) =>
        db.Schedules.AsNoTracking().SingleOrDefaultAsync(s => s.Id == claim.Id && s.LockedUntil == claim.LeaseUntil, ct);

    private async Task AdvanceAsync(WorkClaim claim, Schedule schedule, long digestId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        DateTimeOffset next;
        try
        {
            next = ScheduleMath.NextDue(schedule.TimeZone, schedule.Days, schedule.Times, now);
        }
        catch (ArgumentException)
        {
            // Without this a broken row would stay due, and be claimed again every lease.
            logger.ScheduleBroken(digestId);
            next = now + _brokenScheduleDelay;
        }

        await db.Schedules
            .Where(s => s.Id == claim.Id && s.LockedUntil == claim.LeaseUntil)
            .ExecuteUpdateAsync(
                set => set.SetProperty(s => s.NextDueAt, next).SetProperty(s => s.LockedUntil, (DateTimeOffset?)null),
                ct);
    }

    /// <summary>Two hours before the last good window ended; 26 hours for a first digest; never more than 7 days.</summary>
    private async Task<DateTimeOffset> WindowStartAsync(DateTimeOffset now, CancellationToken ct)
    {
        var previous = await db.Digests
            .Where(d => d.Status == DigestStatus.Ok)
            .MaxAsync(d => (DateTimeOffset?)d.WindowEnd, ct);
        var start = previous is { } end && end <= now ? end - _overlap : now - _firstWindow;
        return start < now - _maxWindow ? now - _maxWindow : start;
    }

    private static string Host(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var host = uri.Host.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
