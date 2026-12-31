using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;
using Tokama.Tests.Infrastructure;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>Invented articles of one finished digest, as a quiz reads them.</summary>
internal static class QuizSeed
{
    /// <summary>Long enough for "Show more".</summary>
    public static readonly string Excerpt = string.Join(' ', Enumerable.Repeat(
        "A long enough start of an invented article: what was tried, what it cost, and what the writer would change.", 4));

    /// <summary>What only the model wrote about a pick. None of it may show while a quiz is open.</summary>
    public static readonly string[] Secrets =
        ["canary-summary", "canary-why", "canary-rule", "canary-tab", "canary-quote", "canary-headline"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Picked items are "Picked n", the others "Left n". Returns the feed's id.</summary>
    public static async Task<long> InsertAsync(
        TestDb db, int picked, int leftOut, DateTimeOffset started, string kind = "")
    {
        await using var context = db.NewContext();
        var feed = new Feed
        {
            Url = $"https://journal.example/{Guid.NewGuid():N}",
            Title = "The Invented Journal",
            NextFetchAt = started.AddDays(1),
            FetchInterval = TimeSpan.FromHours(1),
            CreatedAt = started,
        };
        context.Feeds.Add(feed);
        await context.SaveChangesAsync(Ct);
        context.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = started });
        var digest = new DigestRow
        {
            Status = DigestStatus.Ok,
            Trigger = DigestTrigger.Schedule,
            WindowStart = started.AddDays(-1),
            WindowEnd = started,
            StartedAt = started,
            FinishedAt = started.AddMinutes(1),
            Headline = "canary-headline",
            Tabs = [new DigestTab("canary-tab", "canary-tab")],
        };
        context.Digests.Add(digest);
        await context.SaveChangesAsync(Ct);

        string[] titles =
        [
            .. Enumerable.Range(1, picked).Select(i => $"Picked {kind}{i}"),
            .. Enumerable.Range(1, leftOut).Select(i => $"Left {kind}{i}"),
        ];
        var items = titles.Select(title =>
        {
            var url = $"https://journal.example/{feed.Id}/{title.Replace(' ', '-')}";
            return new Item
            {
                FeedId = feed.Id,
                Guid = url,
                Url = url,
                CanonicalUrl = ItemUrl.Canonical(new Uri(url)),
                Title = title,
                Text = Excerpt,
                PublishedAt = started.AddHours(-3),
                FirstSeenAt = started.AddHours(-2),
                ContentHash = [1],
            };
        }).ToList();
        context.Items.AddRange(items);
        await context.SaveChangesAsync(Ct);
        context.DigestItems.AddRange(items.Select(i => new DigestItem { DigestId = digest.Id, ItemId = i.Id, Score = 2 }));
        context.Picks.AddRange(items.Take(picked).Select((item, index) => new Pick
        {
            DigestId = digest.Id,
            ItemId = item.Id,
            Rank = (short)(index + 1),
            Tab = "canary-tab",
            Rule = "canary-rule",
            Weight = PickWeight.High,
            Summary = "canary-summary",
            Why = "canary-why",
            Evidence = ["canary-quote"],
            Title = item.Title,
            SourceTitle = "The Invented Journal",
            Url = item.Url,
            PublishedAt = item.PublishedAt,
        }));
        await context.SaveChangesAsync(Ct);
        return feed.Id;
    }
}
