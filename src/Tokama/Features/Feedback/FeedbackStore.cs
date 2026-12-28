using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Feedback;

internal enum FeedbackResult
{
    Saved,
    NotFound,
    Invalid,
}

/// <summary>Writes one answer: its event and the state it leads to, in one transaction. Every id is checked against the rows.</summary>
internal sealed class FeedbackStore(TokamaDbContext db, TimeProvider time)
{
    public async Task<FeedbackResult> PickAsync(
        long pickId, FeedbackAction action, RatingReason? reason, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var digestId = await db.Picks
            .Where(p => p.Id == pickId)
            .Select(p => (long?)p.DigestId)
            .SingleOrDefaultAsync(ct);
        if (digestId is null)
        {
            return FeedbackResult.NotFound;
        }

        var now = time.GetUtcNow();
        if (action == FeedbackAction.Undo)
        {
            // An update only: undoing nothing must not create a row.
            await db.PickStates.Where(s => s.PickId == pickId).ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Rating, (PickRating?)null)
                    .SetProperty(s => s.Reason, (RatingReason?)null)
                    .SetProperty(s => s.RatedAt, (DateTimeOffset?)null),
                ct);
        }
        else if (action is FeedbackAction.WorthIt or FeedbackAction.NotInterested)
        {
            var rating = action == FeedbackAction.WorthIt ? "worth_it" : "not_interested";
            var why = reason switch
            {
                RatingReason.OffTopic => "off_topic",
                RatingReason.Shallow => "shallow",
                RatingReason.Duplicate => "duplicate",
                RatingReason.AlreadyKnew => "already_knew",
                _ => null,
            };
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO pick_states (pick_id, rating, reason, rated_at, read_at)
                VALUES ({pickId}, {rating}, {why}, {now}, {now})
                ON CONFLICT (pick_id) DO UPDATE SET rating = EXCLUDED.rating, reason = EXCLUDED.reason,
                    rated_at = EXCLUDED.rated_at, read_at = COALESCE(pick_states.read_at, EXCLUDED.read_at)
                """,
                ct);
        }
        else if (action == FeedbackAction.MarkUnread)
        {
            // An update only, as for undo. The rating stays.
            await db.PickStates.Where(s => s.PickId == pickId).ExecuteUpdateAsync(
                set => set.SetProperty(s => s.ReadAt, (DateTimeOffset?)null), ct);
        }
        else
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO pick_states (pick_id, read_at) VALUES ({pickId}, {now})
                ON CONFLICT (pick_id) DO UPDATE SET read_at = COALESCE(pick_states.read_at, EXCLUDED.read_at)
                """,
                ct);
        }

        db.FeedbackEvents.Add(new FeedbackEvent
        {
            DigestId = digestId.Value,
            PickId = pickId,
            Action = action,
            Reason = reason,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return FeedbackResult.Saved;
    }

    public async Task<FeedbackResult> MissAsync(
        long digestId, long itemId, FeedbackAction action, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Locked: pruning cannot delete the row between this check and the insert.
        var sent = db.DigestItems.Where(i => i.DigestId == digestId && i.ItemId == itemId);
        if (await sent.ExecuteUpdateAsync(set => set.SetProperty(i => i.Score, i => i.Score), ct) == 0)
        {
            return FeedbackResult.NotFound;
        }

        if (await db.Picks.AnyAsync(p => p.DigestId == digestId && p.ItemId == itemId, ct))
        {
            return FeedbackResult.Invalid;
        }

        var now = time.GetUtcNow();
        if (action == FeedbackAction.ShouldHavePicked)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO missed_picks (digest_id, item_id, created_at) VALUES ({digestId}, {itemId}, {now}) ON CONFLICT DO NOTHING", ct);
        }
        else
        {
            await db.MissedPicks.Where(m => m.DigestId == digestId && m.ItemId == itemId).ExecuteDeleteAsync(ct);
        }

        db.FeedbackEvents.Add(new FeedbackEvent
        {
            DigestId = digestId,
            ItemId = itemId,
            Action = action,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return FeedbackResult.Saved;
    }
}
