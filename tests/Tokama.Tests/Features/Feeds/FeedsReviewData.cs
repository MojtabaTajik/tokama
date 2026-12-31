using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Icons;
using Tokama.Tests.Infrastructure;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.Feeds;

/// <summary>
/// Rows for the visual review of <c>/feeds</c> (see <see cref="ReviewHost"/>): the owner follows a feed for every problem
/// chip (failing and not answering, refused, too large, gone, and a FeedBurner feed never read), a feed being read for the
/// first time, and working feeds whose newest post is 2 hours, 1 day, 12 days and 4 months old. The times are relative to
/// the review host's fixed clock. For the pace and picks of a row there is a busy feed with nothing picked, a
/// weekly and a monthly one with picks, a new one with one post, and one silent since October. Their digests are left out
/// without <c>activity</c>, so that they do not show on <c>/today</c>.
/// </summary>
internal static class FeedsReviewData
{
    // TokamaWebFactory's FakeTimeProvider start: the review host shows "now" as this moment.
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    public static async Task InsertAsync(string connectionString, bool activity)
    {
        await using var db = new TokamaDbContext(TestDb.Options(connectionString));
        var ct = CancellationToken.None;

        var feeds = new[]
        {
            Feed("gearweekly", "Gear Weekly", status: FeedStatus.Failing, kind: "timeout", errors: 10, fetched: new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero)),
            Feed("oldloaf", "Old Loaf Diaries", status: FeedStatus.Gone, kind: "http_410", errors: 20, fetched: _now.AddDays(-40)),
            Feed("slowmiles", null, site: null, kind: "http_404", errors: 1, url: "https://feeds.feedburner.com/SlowMiles"),
            Feed("cornershelf", "Corner Shelf", status: FeedStatus.Failing, kind: "http_403", errors: 10, fetched: _now.AddDays(-9)),
            Feed("longreads", "The Long Reads", status: FeedStatus.Failing, kind: "too_large", errors: 10, fetched: _now.AddDays(-6)),
            Feed("thewarmhouse", "The Warm House", fetched: null),
            Feed("dailyfix", "The Daily Fix", fetched: _now.AddMinutes(-20)),
            Feed("papertrail", "Paper Trail", fetched: _now.AddMinutes(-20)),
            Feed("kitchenbench", "Kitchen Bench", fetched: _now.AddMinutes(-20)),
            Feed("trailpost", "Trail Post", fetched: _now.AddMinutes(-20)),
            Feed("nameless", "***", fetched: _now.AddMinutes(-20)), // no letter or digit: the rss icon
        };
        db.Feeds.AddRange(feeds);
        // The card under the add form: the hosts on the own network that were allowed.
        foreach (var (host, port) in new[] { ("feeds.example", 8080), ("nas.example", 8443) })
        {
            if (!await db.AllowedHomeHosts.AnyAsync(h => h.Host == host && h.Port == port, ct))
            {
                db.AllowedHomeHosts.Add(new AllowedHomeHost { Host = host, Port = port, CreatedAt = _now });
            }
        }

        await db.SaveChangesAsync(ct);
        db.Subscriptions.AddRange(feeds.Select(f => new Subscription { FeedId = f.Id, CreatedAt = _now }));
        string[] withIcons = ["dailyfix", "papertrail", "kitchenbench"];
        db.FeedIcons.AddRange(withIcons.Select((host, i) =>
            ReviewIcons.For(feeds.Single(f => f.Url.Contains(host, StringComparison.Ordinal)).Id, i, _now)));

        Post("dailyfix", _now.AddHours(-2));
        Post("papertrail", _now.AddDays(-1));
        Post("kitchenbench", _now.AddDays(-12));
        Post("trailpost", _now.AddMonths(-4));
        await db.SaveChangesAsync(ct);

        if (activity)
        {
            await InsertActivityAsync(db, ct);
        }

        void Post(string host, DateTimeOffset publishedAt)
        {
            var feed = feeds.Single(f => f.Url.Contains(host, StringComparison.Ordinal));
            db.Items.Add(new Item
            {
                FeedId = feed.Id,
                Guid = $"{host}-1",
                Title = "A post",
                Text = "A post of the feed.",
                PublishedAt = publishedAt,
                FirstSeenAt = publishedAt,
            });
        }
    }

    private static async Task InsertActivityAsync(TokamaDbContext db, CancellationToken ct)
    {
        var digest = new DigestRow
        {
            Status = DigestStatus.Ok,
            Trigger = DigestTrigger.Schedule,
            WindowStart = _now.AddDays(-2),
            WindowEnd = _now.AddDays(-1),
            StartedAt = _now.AddDays(-1),
            FinishedAt = _now.AddDays(-1).AddMinutes(1),
            Tabs = [new DigestTab("home", "Home")],
        };
        db.Digests.Add(digest);
        await db.SaveChangesAsync(ct);
        short rank = 0;

        // Posts are spread over the last 29 days; the digest ranked the first `ranked` items and picked `picked` of them.
        await AddAsync("wiredesk", "Wire Desk", posts: 120, ranked: 25, picked: 0);
        await AddAsync("slowharbour", "Slow Harbour Weekly", posts: 9, ranked: 14, picked: 3, older: 5);
        await AddAsync("margin", "The Monthly Margin", posts: 1, ranked: 6, picked: 0, older: 5);
        await AddAsync("newshoots", "New Shoots", posts: 1, ranked: 1, picked: 1, addedDaysAgo: 2);
        await AddAsync("lantern", "Lantern Notes", posts: 0, ranked: 0, picked: 0, older: 1);

        async Task AddAsync(string host, string title, int posts, int ranked, int picked, int older = 0, int addedDaysAgo = 60)
        {
            var feed = Feed(host, title, fetched: _now.AddMinutes(-20));
            feed.CreatedAt = _now.AddDays(-addedDaysAgo);
            db.Feeds.Add(feed);
            await db.SaveChangesAsync(ct);
            db.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = feed.CreatedAt });
            var items = Enumerable.Range(0, posts + older)
                .Select(i =>
                {
                    // The older ones are from before the 30 days, 3 October for the silent feed.
                    var published = i < posts
                        ? _now.AddDays(-1).AddHours(-i * 24.0 * 28 / Math.Max(posts, 1))
                        : new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero).AddDays(posts == 0 ? 0 : 15 + i);
                    return new Item
                    {
                        FeedId = feed.Id,
                        Guid = $"{host}-{i}",
                        Title = "A post",
                        Text = "A post of the feed.",
                        PublishedAt = published,
                        FirstSeenAt = published.AddHours(1),
                    };
                })
                .ToList();
            db.Items.AddRange(items);
            await db.SaveChangesAsync(ct);
            db.DigestItems.AddRange(items.Take(ranked).Select(i => new DigestItem { DigestId = digest.Id, ItemId = i.Id, Score = 3 }));
            db.Picks.AddRange(items.Take(picked).Select(i => new Pick
            {
                DigestId = digest.Id,
                ItemId = i.Id,
                Rank = ++rank,
                Tab = "home",
                Rule = "Home energy",
                Weight = PickWeight.Med,
                Title = "A post",
                SourceTitle = title,
                Url = "https://example.com/",
                PublishedAt = i.PublishedAt,
                Summary = "A summary.",
                Why = "A reason.",
                Evidence = ["a post of the feed"],
            }));
            await db.SaveChangesAsync(ct);
        }
    }

    private static Feed Feed(
        string host, string? title, string? site = "", FeedStatus status = FeedStatus.Active, string? kind = null, int errors = 0,
        DateTimeOffset? fetched = null, string? url = null) =>
        new()
        {
            Url = url ?? $"https://{host}.example/feed",
            Title = title,
            SiteUrl = site is null ? null : $"https://{host}.example/",
            Status = status,
            LastErrorKind = kind,
            ConsecutiveErrors = errors,
            LastFetchedAt = fetched,
            NextFetchAt = _now,
            FetchInterval = TimeSpan.FromHours(1),
            CreatedAt = _now.AddDays(-60),
        };
}
