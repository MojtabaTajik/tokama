using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using DigestEntity = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Shared.Data;

public sealed class SchemaRulesTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Second_profile_for_the_same_user_fails()
    {
        var userId = TestOwner.Id;

        await using var second = db.NewContext();
        second.Profiles.Add(new Profile { UserId = userId, CreatedAt = _now });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync(Ct));
        AssertUnique(ex.InnerException, "ix_profiles_user_id");
    }

    [Fact]
    public async Task Second_pick_of_the_same_item_fails()
    {
        await using var context = db.NewContext();
        var item = await AddItemAsync(context);
        var d1 = await AddDigestAsync(context);
        var d2 = await AddDigestAsync(context);
        context.Picks.Add(NewPick(d1.Id, item.Id, 1));
        await context.SaveChangesAsync(Ct);

        await using var second = db.NewContext();
        second.Picks.Add(NewPick(d2.Id, item.Id, 1));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync(Ct));
        AssertUnique(ex.InnerException, "ix_picks_item_id");
    }

    [Fact]
    public async Task Picks_whose_item_was_pruned_do_not_collide()
    {
        await using var context = db.NewContext();
        var digest = await AddDigestAsync(context);

        context.Picks.AddRange(NewPick(digest.Id, null, 1), NewPick(digest.Id, null, 2));
        await context.SaveChangesAsync(Ct);

        await using var read = db.NewContext();
        Assert.Equal(2, await read.Picks.AsNoTracking().CountAsync(p => p.DigestId == digest.Id, Ct));
    }

    [Fact]
    public async Task Inserting_an_existing_item_with_on_conflict_does_nothing()
    {
        await using var context = db.NewContext();
        var item = await AddItemAsync(context);

        await using var ds = NpgsqlDataSource.Create(db.ConnectionString);
        await using (var insert = ds.CreateCommand(
                         "INSERT INTO items (feed_id, guid, title, text, published_at, first_seen_at, content_hash) " +
                         "VALUES ($1, $2, 'other', 'other', $3, $3, '\\x02') ON CONFLICT (feed_id, guid) DO NOTHING"))
        {
            insert.Parameters.AddWithValue(item.FeedId);
            insert.Parameters.AddWithValue(item.Guid);
            insert.Parameters.AddWithValue(_now);
            Assert.Equal(0, await insert.ExecuteNonQueryAsync(Ct));
        }

        await using var read = db.NewContext();
        var stored = await read.Items.AsNoTracking().SingleAsync(i => i.Id == item.Id, Ct);
        Assert.Equal("t", stored.Title);
        Assert.Equal(1, await read.Items.AsNoTracking().CountAsync(i => i.FeedId == item.FeedId, Ct));
    }

    [Fact]
    public async Task Second_subscription_to_the_same_feed_fails()
    {
        await using var context = db.NewContext();
        var feed = await AddFeedAsync(context);
        context.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = _now });
        await context.SaveChangesAsync(Ct);

        await using var second = db.NewContext();
        second.Subscriptions.Add(new Subscription { FeedId = feed.Id, CreatedAt = _now });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync(Ct));
        AssertUnique(ex.InnerException, "pk_subscriptions");
    }

    [Fact]
    public async Task Values_are_stored_in_their_documented_text_forms()
    {
        long pickId, digestId;
        await using (var context = db.NewContext())
        {
            var digest = new DigestEntity
            {
                Status = DigestStatus.Ok,
                Trigger = DigestTrigger.Schedule,
                WindowStart = _now,
                WindowEnd = _now,
                StartedAt = _now,
                Tabs = [new DigestTab("ai", "AI news")],
            };
            context.Digests.Add(digest);
            await context.SaveChangesAsync(Ct);
            var pick = NewPick(digest.Id, null, 1);
            pick.AlsoCovered = [new AlsoCoveredLink("Site", "Same story", "https://example.com/same")];
            context.Picks.Add(pick);
            await context.SaveChangesAsync(Ct);
            context.PickStates.Add(new PickState
            {
                PickId = pick.Id,
                Rating = PickRating.NotInterested,
                Reason = RatingReason.AlreadyKnew,
            });
            await context.SaveChangesAsync(Ct);
            (pickId, digestId) = (pick.Id, digest.Id);
        }

        await using var ds = NpgsqlDataSource.Create(db.ConnectionString);

        await using (var state = ds.CreateCommand("SELECT rating, reason FROM pick_states WHERE pick_id = $1"))
        {
            state.Parameters.AddWithValue(pickId);
            await using var reader = await state.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal("not_interested", reader.GetString(0));
            Assert.Equal("already_knew", reader.GetString(1));
        }

        await using (var tabs = ds.CreateCommand("SELECT tabs->0->>'key', tabs->0->>'label' FROM digests WHERE id = $1"))
        {
            tabs.Parameters.AddWithValue(digestId);
            await using var reader = await tabs.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal("ai", reader.GetString(0));
            Assert.Equal("AI news", reader.GetString(1));
        }

        await using (var covered = ds.CreateCommand("SELECT also_covered->0->>'url' FROM picks WHERE id = $1"))
        {
            covered.Parameters.AddWithValue(pickId);
            Assert.Equal("https://example.com/same", (string?)await covered.ExecuteScalarAsync(Ct));
        }
    }

    private static void AssertUnique(Exception? inner, string constraint)
    {
        var pg = Assert.IsType<PostgresException>(inner);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
        Assert.Equal(constraint, pg.ConstraintName);
    }

    private static Pick NewPick(long digestId, long? itemId, short rank) => new()
    {
        DigestId = digestId,
        ItemId = itemId,
        Rank = rank,
        Tab = "other",
        Rule = "r",
        Weight = PickWeight.Med,
        Title = "t",
        SourceTitle = "s",
        PublishedAt = _now,
    };

    private static async Task<Feed> AddFeedAsync(TokamaDbContext context)
    {
        var feed = new Feed
        {
            Url = $"https://example.com/{Guid.NewGuid():N}",
            Status = FeedStatus.Active,
            NextFetchAt = _now,
            CreatedAt = _now,
        };
        context.Feeds.Add(feed);
        await context.SaveChangesAsync(Ct);
        return feed;
    }

    private static async Task<Item> AddItemAsync(TokamaDbContext context)
    {
        var feed = await AddFeedAsync(context);
        var item = new Item
        {
            FeedId = feed.Id,
            Guid = Guid.NewGuid().ToString("N"),
            Title = "t",
            Text = "x",
            PublishedAt = _now,
            FirstSeenAt = _now,
            ContentHash = [1],
        };
        context.Items.Add(item);
        await context.SaveChangesAsync(Ct);
        return item;
    }

    private static async Task<DigestEntity> AddDigestAsync(TokamaDbContext context)
    {
        var digest = new DigestEntity
        {
            Status = DigestStatus.Ok,
            Trigger = DigestTrigger.Schedule,
            WindowStart = _now,
            WindowEnd = _now,
            StartedAt = _now,
        };
        context.Digests.Add(digest);
        await context.SaveChangesAsync(Ct);
        return digest;
    }
}
