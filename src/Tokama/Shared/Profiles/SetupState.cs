using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Shared.Profiles;

/// <summary>
/// The three things a digest needs from the reader, and which of them are there. The one answer for every page that
/// asks for a missing one.
/// </summary>
public sealed record SetupState(bool HasFeeds, bool HasInterests, ApiKeyStatus? Key, ApiKeyInvalidReason? KeyReason)
{
    public bool HasKey => Key == ApiKeyStatus.Valid;

    public static async Task<SetupState> ReadAsync(TokamaDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        // One query, on the one row that is always there.
        var row = await db.Accounts.AsNoTracking()
            .Select(a => new
            {
                HasFeeds = db.Subscriptions.Any(),
                Interests = db.Interests
                    .OrderByDescending(i => i.SavedAt).ThenByDescending(i => i.Id)
                    .Select(i => i.Text)
                    .FirstOrDefault(),
                // Never the ciphertext: the pages need only the state.
                Key = db.ApiKeys.Select(k => (ApiKeyStatus?)k.Status).SingleOrDefault(),
                KeyReason = db.ApiKeys.Select(k => k.InvalidReason).SingleOrDefault(),
            })
            .SingleAsync(ct);
        return new SetupState(row.HasFeeds, !string.IsNullOrWhiteSpace(row.Interests), row.Key, row.KeyReason);
    }
}
