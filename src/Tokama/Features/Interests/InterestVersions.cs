using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Interests;

/// <summary>One stored version of a list.</summary>
internal sealed record SavedVersion(long Id, string Text, DateTimeOffset SavedAt);

/// <summary>
/// The saved versions of the list. Current = the greatest <c>saved_at</c>, ties by the greatest <c>id</c>
/// (the rule written on <see cref="Interest"/>).
/// </summary>
internal static class InterestVersions
{
    /// <summary>How many versions are kept.</summary>
    public const int Kept = 10;

    /// <summary>At most two versions, newest first: index 0 is the current one, index 1 the previous one.</summary>
    public static async Task<IReadOnlyList<SavedVersion>> LatestAsync(TokamaDbContext db, CancellationToken ct) =>
        await db.Interests.AsNoTracking()
            .OrderByDescending(i => i.SavedAt).ThenByDescending(i => i.Id)
            .Select(i => new SavedVersion(i.Id, i.Text, i.SavedAt))
            .Take(2)
            .ToListAsync(ct);

    /// <summary>
    /// Adds a version and deletes all but the newest <see cref="Kept"/>, in one transaction, when the current version is
    /// still <paramref name="baseId"/>, the one the list was made from (0: nothing was saved). When it is another one,
    /// nothing is written and its id is returned. A text that is current already writes nothing and is no conflict.
    /// <paramref name="answered"/>, the topic of an offer that this version takes up, is stored with it.
    /// </summary>
    public static async Task<long?> SaveAsync(
        TokamaDbContext db, long baseId, string text, DateTimeOffset savedAt, CancellationToken ct,
        string? answered = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Read in the transaction: of two saves the second one sees what the first one stored.
        var current = await LatestAsync(db, ct) is [var newest, ..] ? newest : null;
        if (string.Equals(current?.Text, text, StringComparison.Ordinal))
        {
            return null;
        }

        if ((current?.Id ?? 0) != baseId)
        {
            return current?.Id ?? 0;
        }

        db.Interests.Add(new Interest { Text = text, SavedAt = savedAt });
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM interests
            WHERE id NOT IN (SELECT id FROM interests ORDER BY saved_at DESC, id DESC LIMIT {Kept})
            """, ct);
        if (answered is not null)
        {
            // In the same transaction: a lowered topic without its answer would be offered again at once.
            await TopicTuning.AnswerAsync(db, answered, savedAt, ct);
        }

        await transaction.CommitAsync(ct);
        return null;
    }
}
