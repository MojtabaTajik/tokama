using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Ai;
using Tokama.Shared.Ai.Providers.Anthropic;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Infrastructure;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.Digests;

/// <summary>
/// One user who is due for a digest now: interests, a daily schedule at 07:00 Amsterdam (06:00 UTC), a stored key and
/// two feeds. Rows are written and read as the superuser.
/// </summary>
internal sealed class DigestWorld
{
    public const string ApiKey = "sk-ant-api03-canary-key-000000000000000000";

    /// <summary>The model a new key gets: the first enabled one of the catalog, so that no test names it.</summary>
    public static readonly string Model = AiModelCatalog
        .Load(typeof(AnthropicProvider).Assembly, "Tokama.Shared.Ai.Providers.Anthropic.models.json")
        .Models.First(m => m.Enabled).Id;

    private readonly TestDb _db;

    private DigestWorld(TestDb db, long userId)
    {
        _db = db;
        UserId = userId;
    }

    public long UserId { get; }

    public long FeedA { get; private set; }

    public long FeedB { get; private set; }

    private static DateTimeOffset Now => DigestHarness.Now;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>For a user that the test made another way, without a schedule or any other row.</summary>
    public static DigestWorld For(TestDb db, long userId) => new(db, userId);

    public static async Task<DigestWorld> CreateAsync(TestDb db, string name = "reader", bool interests = true, bool feeds = true, bool key = true)
    {
        await using var context = db.NewContext();
        var userId = TestOwner.Id;
        var world = new DigestWorld(db, userId);
        context.Schedules.Add(new Schedule
        {
            TimeZone = "Europe/Amsterdam",
            Days = [1, 2, 3, 4, 5, 6, 7],
            Times = [new TimeOnly(7, 0)],
            NextDueAt = Now,
            UpdatedAt = Now.AddDays(-1),
        });
        await context.SaveChangesAsync(Ct);
        if (interests)
        {
            await world.InterestsAsync(DigestAnswers.InterestsText, Now.AddDays(-1));
        }

        if (feeds)
        {
            world.FeedA = await world.FeedAsync($"Feed A of {name}", $"https://a.{name}.test/feed.xml");
            world.FeedB = await world.FeedAsync($"Feed B of {name}", $"https://b.{name}.test/feed.xml");
        }

        if (key)
        {
            await ApiKeyRows.SeedAsync(db, ApiKey);
            await world.SqlAsync($"UPDATE api_keys SET model = {Model}");
        }

        return world;
    }

    /// <summary>The four items most tests rank; prompt id 1 is the newest, "alpha".</summary>
    public async Task<long[]> FourItemsAsync() =>
    [
        await ItemAsync(FeedA, "alpha", hoursAgo: 1),
        await ItemAsync(FeedB, "beta", hoursAgo: 2),
        await ItemAsync(FeedA, "gamma", hoursAgo: 3),
        await ItemAsync(FeedB, "delta", hoursAgo: 4),
    ];

    public async Task InterestsAsync(string text, DateTimeOffset savedAt)
    {
        await using var context = _db.NewContext();
        context.Interests.Add(new Interest { Text = text, SavedAt = savedAt });
        await context.SaveChangesAsync(Ct);
    }

    public async Task<long> FeedAsync(string title, string url, bool subscribe = true)
    {
        await using var context = _db.NewContext();
        var feed = new Feed
        {
            Url = url,
            Title = title,
            Status = FeedStatus.Active,
            NextFetchAt = Now.AddDays(1),
            FetchInterval = TimeSpan.FromHours(1),
            CreatedAt = Now,
        };
        context.Feeds.Add(feed);
        await context.SaveChangesAsync(Ct);
        if (subscribe)
        {
            context.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = Now });
            await context.SaveChangesAsync(Ct);
        }

        return feed.Id;
    }

    /// <summary>An item with a judgeable text of its own, seen <paramref name="hoursAgo"/> hours before the run.</summary>
    public async Task<long> ItemAsync(
        long feedId, string marker, double hoursAgo, string? title = null, string? text = null,
        string? canonicalUrl = null, string? author = null, bool noUrl = false, TimeSpan? age = null)
    {
        await using var context = _db.NewContext();
        var item = new Item
        {
            FeedId = feedId,
            Guid = marker,
            Url = noUrl ? null : $"https://site-{marker}.test/{marker}",
            CanonicalUrl = canonicalUrl,
            Author = author,
            Title = title ?? $"The {marker} benchmark results",
            Text = text ?? DigestAnswers.Text(marker),
            PublishedAt = Now.AddHours(-hoursAgo) - (age ?? TimeSpan.FromHours(1)), // how old it was when first seen
            FirstSeenAt = Now.AddHours(-hoursAgo),
            ContentHash = [1],
        };
        context.Items.Add(item);
        await context.SaveChangesAsync(Ct);
        return item.Id;
    }

    /// <summary>A digest of an earlier run, with a pick for each item given.</summary>
    public async Task<long> EarlierDigestAsync(
        DateTimeOffset startedAt, DigestStatus status = DigestStatus.Ok, string? errorKind = null, params Pick[] picks)
    {
        await using var context = _db.NewContext();
        var digest = new DigestRow
        {
            Status = status,
            ErrorKind = errorKind,
            Trigger = DigestTrigger.Schedule,
            WindowStart = startedAt.AddHours(-24),
            WindowEnd = startedAt,
            StartedAt = startedAt,
            FinishedAt = status == DigestStatus.Running ? null : startedAt,
            Tabs = [new DigestTab("ai", "Machine learning")],
        };
        context.Digests.Add(digest);
        await context.SaveChangesAsync(Ct);
        for (var i = 0; i < picks.Length; i++)
        {
            picks[i].DigestId = digest.Id;
            picks[i].Rank = (short)(i + 1);
            context.Picks.Add(picks[i]);
        }

        await context.SaveChangesAsync(Ct);
        return digest.Id;
    }

    /// <summary>What that digest sent to the model.</summary>
    public async Task SentAsync(long digestId, params long[] itemIds)
    {
        await using var context = _db.NewContext();
        context.DigestItems.AddRange(itemIds.Select(id => new DigestItem { DigestId = digestId, ItemId = id }));
        await context.SaveChangesAsync(Ct);
    }

    public async Task<List<DigestRow>> DigestsAsync()
    {
        await using var context = _db.NewContext();
        return await context.Digests.AsNoTracking().OrderBy(d => d.Id).ToListAsync(Ct);
    }

    /// <summary>The newest digest.</summary>
    public async Task<DigestRow> DigestAsync() => (await DigestsAsync())[^1];

    public async Task<List<Pick>> PicksAsync(long digestId)
    {
        await using var context = _db.NewContext();
        return await context.Picks.AsNoTracking().Where(p => p.DigestId == digestId).OrderBy(p => p.Rank).ToListAsync(Ct);
    }

    public async Task<List<DigestItem>> ItemsAsync(long digestId)
    {
        await using var context = _db.NewContext();
        return await context.DigestItems.AsNoTracking().Where(i => i.DigestId == digestId).OrderBy(i => i.ItemId).ToListAsync(Ct);
    }

    public async Task<List<DigestRejection>> RejectionsAsync(long digestId)
    {
        await using var context = _db.NewContext();
        return await context.DigestRejections.AsNoTracking().Where(r => r.DigestId == digestId)
            .OrderBy(r => r.Round).ThenBy(r => r.Kind).ToListAsync(Ct);
    }

    public async Task<Schedule> ScheduleAsync()
    {
        await using var context = _db.NewContext();
        return await context.Schedules.AsNoTracking().SingleAsync(Ct);
    }

    /// <summary>A change that SQL would have to write differently for each database: times, arrays.</summary>
    public async Task EditScheduleAsync(Action<Schedule> change)
    {
        await using var context = _db.NewContext();
        change(await context.Schedules.SingleAsync(Ct));
        await context.SaveChangesAsync(Ct);
    }

    public async Task SqlAsync(FormattableString sql)
    {
        await using var context = _db.NewContext();
        await context.Database.ExecuteSqlAsync(sql, Ct);
    }
}
