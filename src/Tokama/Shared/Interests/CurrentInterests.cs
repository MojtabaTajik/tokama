using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;

namespace Tokama.Shared.Interests;

/// <summary>The reader's list as other slices read it. Only the Interests slice writes it.</summary>
public static class CurrentInterests
{
    /// <summary>The newest saved text, by the rule of <see cref="Data.Entities.Interest"/>. Null before the first save.</summary>
    public static Task<string?> CurrentInterestsAsync(this TokamaDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Interests
            .OrderByDescending(i => i.SavedAt).ThenByDescending(i => i.Id)
            .Select(i => i.Text)
            .FirstOrDefaultAsync(ct);
    }
}
