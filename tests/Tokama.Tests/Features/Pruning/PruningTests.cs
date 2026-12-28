using System.Data.Common;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Tokama.Features.Pruning;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Fetching;
using Tokama.Tests.Infrastructure;
using DigestEntity = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.Pruning;

/// <summary>The daily pass against a real Postgres, on a fake clock.</summary>
public sealed class PruningTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Days(double days) => TimeSpan.FromDays(days);

    [Fact]
    public async Task Nothing_still_needed_is_deleted()
    {
        await using var h = await PruneHarness.CreateAsync(db);

        var busy = await h.AddFeedAsync();
        await h.AddItemsAsync(busy, 235, Days(10));
        var windowItems = await h.AddItemsAsync(busy, 5, Days(1));

        var quiet = await h.AddFeedAsync();
        var quietItems = await h.AddItemsAsync(quiet, 30, Days(300));

        var unfollowed = await h.AddFeedAsync(followed: false, orphaned: Days(45));
        var listed = await h.AddItemsAsync(unfollowed, 3, Days(50));

        var justRemoved = await h.AddFeedAsync(followed: false);
        await h.AddItemsAsync(justRemoved, 3, Days(100));

        var followedAgain = await h.AddFeedAsync(orphaned: Days(40));

        var trimmed = await h.AddFeedAsync();
        var trimmedItems = await h.AddItemsAsync(trimmed, PruneRunner.KeepNewestPerFeed + 5, Days(61));

        var dead = await h.AddFeedAsync(followed: false, orphaned: Days(32));
        await h.AddItemsAsync(dead, 3, Days(100));

        await using (var context = h.Db.NewContext())
        {
            var done = NewDigest(DigestStatus.Ok, h.Now - Days(45));
            var running = NewDigest(DigestStatus.Running, h.Now);
            context.AddRange(done, running);
            context.Add(new Interest { Text = "i", SavedAt = h.Now });
            context.Add(new Schedule { TimeZone = "Europe/Amsterdam", Days = [1], Times = [new(7, 0)], NextDueAt = h.Now, UpdatedAt = h.Now });
            await context.SaveChangesAsync(Ct);
            context.AddRange(windowItems.Select(id => new DigestItem { DigestId = running.Id, ItemId = id }));
            context.AddRange(listed.Select(id => new DigestItem { DigestId = done.Id, ItemId = id }));
            context.Add(new DigestItem { DigestId = done.Id, ItemId = quietItems[0] });
            context.Add(new DigestRejection { DigestId = done.Id, Kind = "quote_not_found", Count = 1 });
            var pick = NewPick(done, quietItems[0]);
            context.Add(pick);
            await context.SaveChangesAsync(Ct);
            context.Add(new PickState { PickId = pick.Id });
            context.Add(new MissedPick { DigestId = done.Id, ItemId = listed[0], CreatedAt = h.Now });
            context.Add(new FeedbackEvent { DigestId = done.Id, PickId = pick.Id, ItemId = quietItems[0], Action = FeedbackAction.Click, CreatedAt = h.Now });
            await context.SaveChangesAsync(Ct);
        }

        var before = await UntouchedAsync(h);
        var itemsBefore = await RowsAsync<Item>(h);
        var trimmedAway = trimmedItems[^5..];
        var goingItems = await RowsAsync<Item>(h, i => trimmedAway.Contains(i.Id) || i.FeedId == dead);

        var result = await h.PruneAsync();

        Assert.Equal(new(5, 1, 1), result);
        Assert.Equal(before, await UntouchedAsync(h));
        Assert.Equal(itemsBefore.Except(goingItems), await RowsAsync<Item>(h));
        Assert.Equal(
            new[] { busy, quiet, unfollowed, justRemoved, followedAgain, trimmed },
            await h.ReadAsync(c => c.Feeds.OrderBy(f => f.Id).Select(f => f.Id).ToListAsync(Ct)));
        var at = h.Now;
        Assert.Equal([justRemoved], await h.ReadAsync(c => c.Feeds.Where(f => f.OrphanedAt == at).Select(f => f.Id).ToListAsync(Ct)));
        Assert.Equal(0, await h.CountAsync<Feed>(f => f.Id == followedAgain && f.OrphanedAt != null));
        await h.SubscribeAsync(justRemoved);
    }

    [Fact]
    public async Task A_feed_nobody_follows_and_no_digest_used_goes_at_the_next_nightly_pass_and_not_at_a_restart()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var feed = await h.AddFeedAsync(followed: false);
        await h.AddItemsAsync(feed, 2, Days(1));
        // The icon goes with its feed.
        await h.AddAsync(new FeedIcon { FeedId = feed, NextCheckAt = h.Now });
        // And an article page with its item.
        var items = await h.ReadAsync(c => c.Items.Select(i => i.Id).ToListAsync(Ct));
        await h.AddAsync([.. items.Select(id => new ItemPage { ItemId = id, FeedId = feed, DueAt = h.Now })]);

        Assert.Equal(0, (await h.PruneAsync()).FeedsDeleted);
        h.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(0, (await h.PruneAsync()).FeedsDeleted);
        h.Clock.Advance(Days(1));
        Assert.Equal(1, (await h.PruneAsync()).FeedsDeleted);
        Assert.Equal(0, await h.CountAsync<Item>());
        Assert.Equal(0, await h.CountAsync<FeedIcon>());
        Assert.Equal(0, await h.CountAsync<ItemPage>());
    }

    [Fact]
    public async Task An_unfollowed_feed_that_a_digest_used_waits_for_the_long_limit()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var feed = await h.AddFeedAsync(followed: false);
        await DigestReadAsync(h, await h.AddItemsAsync(feed, 1, Days(1)));

        for (var day = 0; day < 3; day++)
        {
            Assert.Equal(0, (await h.PruneAsync()).FeedsDeleted);
            h.Clock.Advance(Days(1));
        }

        h.Clock.Advance(Days(60));
        Assert.Equal(1, (await h.PruneAsync()).FeedsDeleted);
    }

    [Fact]
    public async Task A_new_feed_without_a_follower_yet_stays_and_the_follow_keeps_it()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var feed = await h.AddFeedAsync(followed: false);

        Assert.Equal(0, (await h.PruneAsync()).FeedsDeleted);
        await h.SubscribeAsync(feed);
        h.Clock.Advance(Days(1));

        Assert.Equal(0, (await h.PruneAsync()).FeedsDeleted);
        Assert.Equal(1, await h.CountAsync<Feed>(f => f.Id == feed && f.OrphanedAt == null));
    }

    [Fact]
    public async Task Old_entries_do_not_come_back()
    {
        var clock = new FakeTimeProvider(PruneHarness.Start);
        await using var prune = await PruneHarness.CreateAsync(db, clock);
        // More than the 400 that pruning keeps, in less than a day.
        using var fetch = await FetchHarness.CreateAsync(db, sharedClock: clock, settings: new() { ["Fetching:MaxNewItemsPerDay"] = "600" });

        var posts = Posts(0, 205);
        await using var server = await ServeAsync(posts);
        var feed = await fetch.AddFeedAsync(FetchHarness.Canonical(server.Url("/feed")));
        Assert.True(await fetch.RunOnceAsync());
        Assert.Equal(200, (await fetch.ItemsAsync(feed)).Count);

        posts.AddRange(Posts(205, 200));
        await fetch.AdvanceToNextFetchAsync(feed);
        Assert.True(await fetch.RunOnceAsync());
        posts.AddRange(Posts(405, 1));
        await fetch.AdvanceToNextFetchAsync(feed);
        Assert.True(await fetch.RunOnceAsync());
        var stored = await fetch.ItemsAsync(feed);
        Assert.Equal(401, stored.Count);
        Assert.Equal(200, stored.Count(i => i.FirstSeenAt == PruneHarness.Start));

        clock.Advance(Days(61));
        Assert.Equal(1, (await prune.PruneAsync()).ItemsDeleted);
        var kept = await fetch.ItemsAsync(feed);
        Assert.Equal(stored.Where(i => i.Guid != "p005").Select(i => i.Guid), kept.Select(i => i.Guid)); // the oldest date

        var requests = server.Requests;
        Assert.True(await fetch.RunOnceAsync());
        Assert.Equal(requests + 1, server.Requests);
        Assert.Equal(Identities(kept), Identities(await fetch.ItemsAsync(feed)));
    }

    [Fact]
    public async Task A_renamed_post_brings_no_old_post_back()
    {
        var clock = new FakeTimeProvider(PruneHarness.Start);
        await using var prune = await PruneHarness.CreateAsync(db, clock);
        using var fetch = await FetchHarness.CreateAsync(db, sharedClock: clock);

        var posts = Posts(0, 300);
        await using var server = await ServeAsync(posts);
        var feed = await fetch.AddFeedAsync(FetchHarness.Canonical(server.Url("/feed")));
        Assert.True(await fetch.RunOnceAsync());

        posts[250] = posts[250] with { Guid = "renamed" };
        await fetch.AdvanceToNextFetchAsync(feed);
        Assert.True(await fetch.RunOnceAsync());
        var stored = await fetch.ItemsAsync(feed);
        Assert.Equal(201, stored.Count);

        clock.Advance(Days(61));
        for (var day = 0; day < 2; day++)
        {
            Assert.Equal(0, (await prune.PruneAsync()).ItemsDeleted);
            var requests = server.Requests;
            Assert.True(await fetch.RunOnceAsync());
            Assert.Equal(requests + 1, server.Requests);
            clock.Advance(Days(1));
        }

        Assert.Equal(Identities(stored), Identities(await fetch.ItemsAsync(feed)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_between_the_check_and_the_row_lock_keeps_the_feed(bool follow)
    {
        var change = new BeforeTheRowLock();
        await using var h = await PruneHarness.CreateAsync(db, interceptor: change);
        var feed = await h.AddFeedAsync(followed: false, orphaned: Days(31));
        await DigestReadAsync(h, await h.AddItemsAsync(feed, 1, Days(61))); // so only the long limit can take it
        change.Change = follow ? () => h.SubscribeAsync(feed) : () => h.AddItemsAsync(feed, 1, TimeSpan.Zero);

        var result = await h.PruneAsync();

        Assert.True(change.Made);
        Assert.Equal(0, result.FeedsDeleted);
        Assert.Equal(1, await h.CountAsync<Feed>());
    }

    /// <summary>Runs <see cref="Change"/> once, before the statement that locks a feed's row to delete it.</summary>
    private sealed class BeforeTheRowLock : DbCommandInterceptor
    {
        public Func<Task>? Change { get; set; }

        public bool Made { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Made && Change is { } change && command.CommandText.StartsWith("SELECT id AS \"Value\" FROM feeds", StringComparison.Ordinal))
            {
                Made = true;
                await change();
            }

            return result;
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task The_age_limits_are_strict(int secondsOver, bool stays)
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var over = TimeSpan.FromSeconds(secondsOver);
        var feed = await h.AddFeedAsync();
        await h.AddItemsAsync(feed, PruneRunner.KeepNewestPerFeed, TimeSpan.Zero);
        var item = (await h.AddItemsAsync(feed, 1, Days(60) + over))[0];
        var orphan = await h.AddFeedAsync(followed: false, orphaned: Days(30) + over);
        var withOldItem = await h.AddFeedAsync(followed: false, orphaned: Days(31));
        await DigestReadAsync(h, await h.AddItemsAsync(withOldItem, 1, Days(60) + over));
        await DigestReadAsync(h, await h.AddItemsAsync(orphan, 1, Days(61)));
        var unused = await h.AddFeedAsync(followed: false, orphaned: TimeSpan.FromHours(12) + over);
        await h.AddItemsAsync(unused, 1, Days(1));

        await h.PruneAsync();

        Assert.Equal(stays ? 1 : 0, await h.CountAsync<Item>(i => i.Id == item));
        Assert.Equal(stays ? 1 : 0, await h.CountAsync<Feed>(f => f.Id == orphan));
        Assert.Equal(stays ? 1 : 0, await h.CountAsync<Feed>(f => f.Id == withOldItem));
        Assert.Equal(stays ? 1 : 0, await h.CountAsync<Feed>(f => f.Id == unused));
    }

    [Fact]
    public async Task A_pick_outlives_its_item()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var (pickId, itemId) = await SeedDueItemWithPickAsync(h);

        Assert.Equal(1, (await h.PruneAsync()).ItemsDeleted);

        Assert.Equal(0, await h.CountAsync<Item>(i => i.Id == itemId));
        await using var context = h.Db.NewContext();
        var pick = await context.Picks.FindAsync([pickId], Ct);
        Assert.NotNull(pick);
        Assert.Null(pick.ItemId);
        Assert.Equal(("Snapshot title", "Source", "https://example.com/a", "Ann"), (pick.Title, pick.SourceTitle, pick.Url, pick.Author));
        Assert.Equal(h.Now - TimeSpan.FromHours(3), pick.PublishedAt);
        Assert.Equal(1, await h.CountAsync<PickState>());
        Assert.Equal(0, await h.CountAsync<DigestItem>());
        Assert.Equal(0, await h.CountAsync<MissedPick>());
    }

    [Fact]
    public async Task A_follow_in_progress_wins()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var feed = await h.AddFeedAsync(followed: false, orphaned: Days(31));
        await using var context = h.Db.NewContext();
        await using var follow = await context.Database.BeginTransactionAsync(Ct);
        context.Add(new Subscription { FeedId = feed, CreatedAt = h.Now });
        await context.SaveChangesAsync(Ct);

        var during = await h.PruneAsync();

        Assert.Equal(0, during.FeedsDeleted); // passed over, not waited for
        await follow.CommitAsync(Ct);
        Assert.Equal(1, (await h.PruneAsync()).FeedsReturned);
        Assert.Equal(1, await h.CountAsync<Subscription>());
        Assert.Equal(1, await h.CountAsync<Feed>(f => f.Id == feed && f.OrphanedAt == null));
    }

    [Fact]
    public async Task Two_instances_at_once_delete_each_row_once()
    {
        await using var first = await PruneHarness.CreateAsync(db);
        await using var second = await PruneHarness.CreateAsync(db, first.Clock);
        for (var i = 0; i < 5; i++)
        {
            var feed = await first.AddFeedAsync();
            await first.AddItemsAsync(feed, PruneRunner.KeepNewestPerFeed, TimeSpan.Zero);
            await first.AddItemsAsync(feed, 500, Days(61));
        }

        for (var i = 0; i < 12; i++)
        {
            await first.AddItemsAsync(await first.AddFeedAsync(followed: false, orphaned: Days(31)), 3, Days(61));
        }

        var results = await Task.WhenAll(Task.Run(first.PruneAsync, Ct), Task.Run(second.PruneAsync, Ct));

        Assert.Equal(2500, results.Sum(r => r.ItemsDeleted));
        Assert.Equal(12, results.Sum(r => r.FeedsDeleted));
        Assert.Equal(5 * PruneRunner.KeepNewestPerFeed, await first.CountAsync<Item>());
        Assert.Equal(5, await first.CountAsync<Feed>());
    }

    [Fact]
    public async Task A_pass_that_fails_is_tried_again_the_same_day()
    {
        var fault = new FailOnce("DELETE FROM items");
        await using var h = await PruneHarness.CreateAsync(db, interceptor: fault);
        await SeedDueItemWithPickAsync(h);

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Runner.RunIfDueAsync(Ct));

        Assert.Equal(PruneRunner.KeepNewestPerFeed + 1, await h.CountAsync<Item>());
        Assert.Contains(h.Logs.Lines, l => l.Contains("completed False", StringComparison.Ordinal));
        await h.Runner.RunIfDueAsync(Ct);
        Assert.Equal(PruneRunner.KeepNewestPerFeed, await h.CountAsync<Item>());
    }

    [Fact]
    public async Task The_pass_runs_once_per_UTC_day_at_or_after_its_time()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 2, 59, 0, TimeSpan.Zero));
        await using var h = await PruneHarness.CreateAsync(db, clock);

        async Task<int> PassesAfterAsync(TimeSpan wait)
        {
            clock.Advance(wait);
            await h.Runner.RunIfDueAsync(Ct);
            return h.Logs.Lines.Count(l => l.Contains("Pruning pass:", StringComparison.Ordinal));
        }

        Assert.Equal(0, await PassesAfterAsync(TimeSpan.Zero));
        Assert.Equal(1, await PassesAfterAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(1, await PassesAfterAsync(TimeSpan.FromHours(20)));
        Assert.Equal(1, await PassesAfterAsync(TimeSpan.FromHours(4) - TimeSpan.FromMinutes(1))); // 02:59 the next day
        Assert.Equal(2, await PassesAfterAsync(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task The_database_refuses_to_delete_a_followed_feed()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        var feed = await h.AddFeedAsync();

        var refused = await Assert.ThrowsAsync<PostgresException>(
            () => h.ReadAsync(c => c.Feeds.Where(f => f.Id == feed).ExecuteDeleteAsync(Ct)));

        Assert.Equal("fk_subscriptions_feeds_feed_id", refused.ConstraintName);
        Assert.Equal(1, await h.CountAsync<Subscription>());
    }

    /// <summary>A finished digest that used these items.</summary>
    private static async Task DigestReadAsync(PruneHarness h, long[] items)
    {
        await using var context = h.Db.NewContext();
        var digest = NewDigest(DigestStatus.Ok, h.Now);
        context.Add(digest);
        await context.SaveChangesAsync(Ct);
        context.AddRange(items.Select(id => new DigestItem { DigestId = digest.Id, ItemId = id }));
        await context.SaveChangesAsync(Ct);
    }

    /// <summary>A followed feed full of new items and one old item that has a pick, digest rows and a mark.</summary>
    private static async Task<(long PickId, long ItemId)> SeedDueItemWithPickAsync(PruneHarness h)
    {
        var feed = await h.AddFeedAsync();
        await h.AddItemsAsync(feed, PruneRunner.KeepNewestPerFeed, TimeSpan.Zero);
        var item = (await h.AddItemsAsync(feed, 1, Days(61)))[0];
        await using var context = h.Db.NewContext();
        var digest = NewDigest(DigestStatus.Ok, h.Now);
        context.Add(digest);
        await context.SaveChangesAsync(Ct);
        var pick = NewPick(digest, item);
        context.Add(new DigestItem { DigestId = digest.Id, ItemId = item, Score = 4 });
        context.Add(pick);
        await context.SaveChangesAsync(Ct);
        context.Add(new PickState { PickId = pick.Id });
        context.Add(new MissedPick { DigestId = digest.Id, ItemId = item, CreatedAt = h.Now });
        await context.SaveChangesAsync(Ct);
        return (pick.Id, item);
    }

    /// <summary>Posts in date order, so the order of the rows is the mapper's and not the document's.</summary>
    private static List<(string Guid, string Title, DateTimeOffset Date)> Posts(int from, int count) =>
        [.. Enumerable.Range(from, count).Select(n => ($"p{n:D3}", "t", PruneHarness.Start.AddYears(-2).AddMinutes(n)))];

    /// <summary>Serves <paramref name="posts"/> as they are at each request.</summary>
    private static Task<LocalHttpServer> ServeAsync(List<(string Guid, string Title, DateTimeOffset Date)> posts) =>
        LocalHttpServer.StartAsync(app => app.MapGet("/feed", ctx =>
        {
            ctx.Response.ContentType = "application/rss+xml";
            return ctx.Response.WriteAsync(FeedXml.Rss([.. posts]), Ct);
        }));

    private static IEnumerable<(long, DateTimeOffset)> Identities(IEnumerable<Item> items) => items.Select(i => (i.Id, i.FirstSeenAt));

    [Fact]
    public async Task A_saved_text_goes_after_30_days_and_its_save_stays()
    {
        await using var h = await PruneHarness.CreateAsync(db);
        foreach (var age in new[] { 31, 29 })
        {
            var url = $"https://example.com/{age}";
            var save = new Save { Url = url, CanonicalUrl = url, Title = "t", ReadMinutes = 1, SavedAt = h.Now - Days(age) };
            await h.AddAsync(save);
            await h.AddAsync(new SaveText { SaveId = save.Id, Text = $"text of {age} days" });
        }

        await h.PruneAsync();

        Assert.Equal(["text of 29 days"], await h.ReadAsync(c => c.SaveTexts.Select(t => t.Text).ToListAsync(Ct)));
        Assert.Equal(2, await h.CountAsync<Save>());
    }

    private static DigestEntity NewDigest(DigestStatus status, DateTimeOffset at) => new()
    {
        Status = status,
        Trigger = DigestTrigger.Schedule,
        WindowStart = at - Days(7),
        WindowEnd = at,
        StartedAt = at,
    };

    private static Pick NewPick(DigestEntity digest, long itemId) => new()
    {
        DigestId = digest.Id,
        ItemId = itemId,
        Rank = 1,
        Tab = "other",
        Rule = "r",
        Weight = PickWeight.Low,
        Title = "Snapshot title",
        SourceTitle = "Source",
        Url = "https://example.com/a",
        Author = "Ann",
        PublishedAt = PruneHarness.Start - TimeSpan.FromHours(3),
    };

    /// <summary>The rows of every table a pass must leave alone here, each table with at least one.</summary>
    private static async Task<List<string>> UntouchedAsync(PruneHarness h)
    {
        List<string>[] tables =
        [
            await RowsAsync<Subscription>(h), await RowsAsync<DigestEntity>(h), await RowsAsync<DigestItem>(h),
            await RowsAsync<DigestRejection>(h), await RowsAsync<Pick>(h), await RowsAsync<PickState>(h),
            await RowsAsync<MissedPick>(h), await RowsAsync<FeedbackEvent>(h), await RowsAsync<Interest>(h),
            await RowsAsync<Schedule>(h),
        ];
        Assert.All(tables, t => Assert.NotEmpty(t));
        return [.. tables.SelectMany(t => t)];
    }

    /// <summary>Each row with all its values, in a fixed order.</summary>
    private static async Task<List<string>> RowsAsync<T>(PruneHarness h, Expression<Func<T, bool>>? where = null)
        where T : class
    {
        var rows = await h.ReadAsync(c => c.Set<T>().AsNoTracking().Where(where ?? (_ => true)).ToListAsync(Ct));
        return [.. rows.Select(r => $"{typeof(T).Name} {JsonSerializer.Serialize(r)}").Order(StringComparer.Ordinal)];
    }

    /// <summary>Fails the first statement that starts with <paramref name="start"/>.</summary>
    private sealed class FailOnce(string start) : DbCommandInterceptor
    {
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_failed && command.CommandText.StartsWith(start, StringComparison.Ordinal))
            {
                _failed = true;
                throw new InvalidOperationException("Made to fail.");
            }

            return ValueTask.FromResult(result);
        }
    }
}
