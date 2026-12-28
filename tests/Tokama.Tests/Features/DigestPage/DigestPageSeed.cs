using System.Net;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>
/// One reader and the rows <c>/today</c> reads, written as the superuser. The defaults give a valid row, so a test names
/// only what it checks. "Now" is the factory clock: Monday 2026-12-21 12:00 UTC, 13:00 in Amsterdam.
/// </summary>
internal sealed class DigestPageSeed
{
    public static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    /// <summary>07:02 in Amsterdam, this morning.</summary>
    public static readonly DateTimeOffset ThisMorning = new(2026, 12, 21, 6, 2, 0, TimeSpan.Zero);

    private readonly TestDb _db;

    private DigestPageSeed(TestDb db, long userId)
    {
        _db = db;
        UserId = userId;
    }

    public long UserId { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A reader with a daily 07:00 schedule in Amsterdam, due tomorrow.</summary>
    public static async Task<DigestPageSeed> CreateAsync(TestDb db, bool schedule = true)
    {
        await using var context = db.NewContext();
        var userId = TestOwner.Id;
        if (schedule)
        {
            context.Schedules.Add(new Schedule
            {
                TimeZone = "Europe/Amsterdam",
                Days = [1, 2, 3, 4, 5, 6, 7],
                Times = [new TimeOnly(7, 0)],
                NextDueAt = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero),
                UpdatedAt = Now.AddDays(-1),
            });
            await context.SaveChangesAsync(Ct);
        }

        return new DigestPageSeed(db, userId);
    }

    private static readonly byte[] _oneByte = [1];

    /// <summary>Takes back what a reader has, for a test that goes through several states.</summary>
    public static async Task ResetAsync(TestDb db)
    {
        await using var context = db.NewContext();
        await context.Database.ExecuteSqlAsync(
            $"TRUNCATE digests, schedules, feeds, interests, interest_answers, api_keys CASCADE", TestContext.Current.CancellationToken);
    }

    /// <summary>A feed, interests and a valid key: nothing that a run needs is missing.</summary>
    public async Task ReadyAsync()
    {
        await FeedAsync();
        await InterestsAndKeyAsync();
    }

    /// <summary>What a run needs besides a feed. A key saved before a run is not one that replaces the run's key.</summary>
    public async Task InterestsAndKeyAsync(DateTimeOffset? keySaved = null)
    {
        await SqlAsync($"INSERT INTO interests (text, saved_at) VALUES ('- Running', {Now})");
        await KeyAsync(keySaved);
    }

    public async Task KeyAsync(DateTimeOffset? keySaved = null)
    {
        var saved = keySaved ?? Now;
        await SqlAsync(
            $"INSERT INTO api_keys (id, provider, model, ciphertext, last4, status, checked_at, updated_at) VALUES (1, 'anthropic', 'a-model', {_oneByte}, 'abcd', 'valid', {saved}, {saved})");
    }

    public async Task<long> FeedAsync(string? title = "A feed", FeedStatus status = FeedStatus.Active, string? url = null, bool follow = true)
    {
        await using var context = _db.NewContext();
        var feed = new Feed
        {
            Url = url ?? $"https://{Guid.NewGuid():N}.example/feed",
            Title = title,
            Status = status,
            NextFetchAt = Now.AddDays(1),
            FetchInterval = TimeSpan.FromHours(1),
            CreatedAt = Now,
        };
        context.Feeds.Add(feed);
        await context.SaveChangesAsync(Ct);
        if (follow)
        {
            context.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = Now });
            await context.SaveChangesAsync(Ct);
        }

        return feed.Id;
    }

    /// <summary>Follows a feed that is there already.</summary>
    public async Task SubscribeAsync(long feedId)
    {
        await using var context = _db.NewContext();
        context.Subscriptions.Add(new Subscription { FeedId = feedId, CreatedAt = Now });
        await context.SaveChangesAsync(Ct);
    }

    public async Task<long> ItemAsync(long feedId, string title, string? url = "https://site.example/a", DateTimeOffset? firstSeen = null)
    {
        await using var context = _db.NewContext();
        var item = new Item
        {
            FeedId = feedId,
            Guid = Guid.NewGuid().ToString("N"),
            Url = url,
            Title = title,
            Text = "text",
            PublishedAt = firstSeen ?? Now.AddHours(-8),
            FirstSeenAt = firstSeen ?? Now.AddHours(-8),
            ContentHash = [1],
        };
        context.Items.Add(item);
        await context.SaveChangesAsync(Ct);
        return item.Id;
    }

    public async Task<long> DigestAsync(
        DigestStatus status = DigestStatus.Ok, string? errorKind = null, DateTimeOffset? started = null,
        string? headline = "The headline", int considered = 0, int? inWindow = null, int dropped = 0, DigestTab[]? tabs = null)
    {
        var start = started ?? ThisMorning.AddMinutes(-1);
        await using var context = _db.NewContext();
        var digest = new DigestRow
        {
            Status = status,
            ErrorKind = errorKind,
            Trigger = DigestTrigger.Schedule,
            WindowStart = start.AddDays(-1),
            WindowEnd = start,
            StartedAt = start,
            FinishedAt = status == DigestStatus.Running ? null : start.AddMinutes(1),
            Headline = headline,
            ItemsConsidered = considered,
            ItemsInWindow = inWindow ?? considered + dropped,
            ItemsDropped = dropped,
            Tabs = [.. tabs ?? [new DigestTab("home", "Home"), new DigestTab("running", "Running")]],
        };
        context.Digests.Add(digest);
        await context.SaveChangesAsync(Ct);
        return digest.Id;
    }

    public async Task<long> PickAsync(long digestId, int rank, string title, Action<Pick>? change = null)
    {
        await using var context = _db.NewContext();
        var pick = new Pick
        {
            DigestId = digestId,
            Rank = (short)rank,
            Tab = "home",
            Rule = "Home energy",
            Weight = PickWeight.High,
            Summary = "A summary.",
            Why = "A reason.",
            Evidence = ["words from the article"],
            Title = title,
            SourceTitle = "The Warm House",
            Url = "https://site.example/a",
            PublishedAt = Now.AddHours(-2),
        };
        change?.Invoke(pick);
        context.Picks.Add(pick);
        await context.SaveChangesAsync(Ct);
        return pick.Id;
    }

    public async Task SentAsync(long digestId, long itemId, short? score = 3)
    {
        await using var context = _db.NewContext();
        context.DigestItems.Add(new DigestItem { DigestId = digestId, ItemId = itemId, Score = score });
        await context.SaveChangesAsync(Ct);
    }

    public async Task StateAsync(
        long pickId, PickRating? rating = null, RatingReason? reason = null, bool read = false, DateTimeOffset? ratedAt = null)
    {
        await using var context = _db.NewContext();
        context.PickStates.Add(new PickState
        {
            PickId = pickId,
            Rating = rating,
            Reason = reason,
            RatedAt = rating is null ? null : ratedAt ?? Now,
            ReadAt = read ? Now : null,
        });
        await context.SaveChangesAsync(Ct);
    }

    public async Task MissedAsync(long digestId, long itemId)
    {
        await using var context = _db.NewContext();
        context.MissedPicks.Add(new MissedPick { DigestId = digestId, ItemId = itemId, CreatedAt = Now });
        await context.SaveChangesAsync(Ct);
    }

    public async Task SqlAsync(FormattableString sql)
    {
        await using var context = _db.NewContext();
        await context.Database.ExecuteSqlAsync(sql, Ct);
    }

    /// <summary><c>/today</c> as this reader, on the web host.</summary>
    public async Task<TodayPage> GetAsync(string path = "/today")
    {
        await using var factory = new TokamaWebFactory(_db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        return await TodayPage.GetAsync(client, path);
    }
}

internal sealed record TodayPage(HttpResponseMessage Response, string Html, IHtmlDocument Document)
{
    public static async Task<TodayPage> GetAsync(HttpClient client, string path = "/today")
    {
        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new TodayPage(response, html, new HtmlParser().ParseDocument(html));
    }

    /// <summary>The text of the page's main part, with runs of white space as one space.</summary>
    public string Text => TextOf("main");

    public string TextOf(string selector) =>
        string.Join(' ', Document.QuerySelector(selector)!.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public IReadOnlyList<string> Texts(string selector) =>
        [.. Document.QuerySelectorAll(selector)
            .Select(e => string.Join(' ', e.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))];

    public int Count(string selector) => Document.QuerySelectorAll(selector).Length;

    public IReadOnlyList<string> Tabs => [.. Document.QuerySelectorAll("[data-tab]").Select(t => t.GetAttribute("data-tab")!)];
}
