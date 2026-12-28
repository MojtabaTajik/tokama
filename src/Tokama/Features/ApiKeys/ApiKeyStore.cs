using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.ApiKeys;

/// <summary>The stored key, as the page may see it. Never the ciphertext.</summary>
public sealed record ApiKeyRow(
    string Model, string Last4, ApiKeyStatus Status, ApiKeyInvalidReason? InvalidReason,
    DateTimeOffset CheckedAt, DateTimeOffset UpdatedAt);

/// <param name="Key">The row, or null.</param>
/// <param name="LastUsed">When the newest successful digest finished, among digests that started after this key was saved.</param>
/// <param name="TimeZone">The schedule's IANA zone, or null without a schedule.</param>
/// <param name="SpentThisMonth">What every digest cost that started in this UTC month.</param>
/// <param name="SpentLastMonth">The same for the month before.</param>
public sealed record ApiKeyPageData(
    ApiKeyRow? Key, DateTimeOffset? LastUsed, string? TimeZone, decimal SpentThisMonth, decimal SpentLastMonth);

/// <summary>Web side of the slice: reads what the page shows, saves and deletes the one row.</summary>
public sealed class ApiKeyStore(TokamaDbContext db, TimeProvider time)
{
    public async Task<ApiKeyPageData> ReadAsync(CancellationToken ct)
    {
        var key = await db.ApiKeys.AsNoTracking()
            .Select(k => new ApiKeyRow(k.Model, k.Last4, k.Status, k.InvalidReason, k.CheckedAt, k.UpdatedAt))
            .SingleOrDefaultAsync(ct);

        DateTimeOffset? lastUsed = null;
        decimal thisMonth = 0, lastMonth = 0;
        if (key is not null)
        {
            var checkedAt = key.CheckedAt;
            lastUsed = await db.Digests.AsNoTracking()
                .Where(d => d.Status == DigestStatus.Ok && d.FinishedAt != null && d.StartedAt >= checkedAt)
                .MaxAsync(d => d.FinishedAt, ct);

            // Every status: a failed or abandoned run was billed too.
            var now = time.GetUtcNow();
            var monthStart = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
            var before = monthStart.AddMonths(-1);
            var spent = await db.Digests.AsNoTracking()
                .Where(d => d.StartedAt >= before)
                .GroupBy(d => d.StartedAt >= monthStart)
                .Select(g => new { Current = g.Key, Sum = g.Sum(d => d.CostUsd) })
                .ToListAsync(ct);
            thisMonth = spent.Where(m => m.Current).Sum(m => m.Sum);
            lastMonth = spent.Where(m => !m.Current).Sum(m => m.Sum);
        }

        var timeZone = await db.Schedules.AsNoTracking()
            .Select(s => s.TimeZone)
            .SingleOrDefaultAsync(ct);

        return new ApiKeyPageData(key, lastUsed, timeZone, thisMonth, lastMonth);
    }

    /// <summary>True while there is no working key. The amber dot in the settings menu.</summary>
    public async Task<bool> NeedsAttentionAsync(CancellationToken ct) =>
        !await db.ApiKeys.AsNoTracking().AnyAsync(k => k.Status == ApiKeyStatus.Valid, ct);

    /// <summary>
    /// Writes the one row: a new key replaces the old one whole, and the row becomes valid with no invalid
    /// reason. <c>checked_at</c> changes here and nowhere else, so it names the key that was saved.
    /// </summary>
    public async Task SaveAsync(string provider, string model, byte[] ciphertext, string last4, CancellationToken ct)
    {
        var now = time.GetUtcNow();

        if (await UpdateAsync(provider, model, ciphertext, last4, now, ct) > 0)
        {
            return;
        }

        db.ApiKeys.Add(new ApiKey
        {
            Provider = provider,
            Model = model,
            Ciphertext = ciphertext,
            Last4 = last4,
            Status = ApiKeyStatus.Valid,
            CheckedAt = now,
            UpdatedAt = now,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            // A concurrent first save inserted the row. Ours replaces it.
            db.ChangeTracker.Clear();
            await UpdateAsync(provider, model, ciphertext, last4, now, ct);
        }
    }

    public Task<int> DeleteAsync(CancellationToken ct) => db.ApiKeys.ExecuteDeleteAsync(ct);

    private Task<int> UpdateAsync(
        string provider, string model, byte[] ciphertext, string last4, DateTimeOffset now, CancellationToken ct) =>
        db.ApiKeys.ExecuteUpdateAsync(
            set => set
                .SetProperty(k => k.Provider, provider)
                .SetProperty(k => k.Model, model)
                .SetProperty(k => k.Ciphertext, ciphertext)
                .SetProperty(k => k.Last4, last4)
                .SetProperty(k => k.Status, ApiKeyStatus.Valid)
                .SetProperty(k => k.InvalidReason, (ApiKeyInvalidReason?)null)
                .SetProperty(k => k.CheckedAt, now)
                .SetProperty(k => k.UpdatedAt, now),
            ct);
}
