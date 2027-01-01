using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Saves;

internal sealed class SaveStore(TokamaDbContext db, ExtensionTokens tokens, TimeProvider time, ILogger<SaveStore> logger)
{
    private static readonly TimeSpan _undoWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Stores the page unless its canonical address is saved already: then nothing changes and <c>Added</c> is false.
    /// </summary>
    public async Task<(long Id, bool Added)> AddAsync(SaveContent content, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var kind = SnakeCaseEnumConverter.ToSnake(content.Kind.ToString());
        var now = time.GetUtcNow();
        var added = await db.Database.SqlQuery<long>(
            $"""
            INSERT INTO saves (url, canonical_url, title, kind, read_minutes, truncated, saved_at)
            VALUES ({content.Url}, {content.CanonicalUrl}, {content.Title}, {kind}, {content.ReadMinutes}, {content.Truncated}, {now})
            ON CONFLICT (canonical_url) DO NOTHING
            RETURNING id
            """).ToListAsync(ct);
        if (added.Count == 0)
        {
            return (await db.Saves.Where(s => s.CanonicalUrl == content.CanonicalUrl).Select(s => s.Id).SingleAsync(ct), false);
        }

        var id = added[0];
        if (content.Text is not null)
        {
            db.SaveTexts.Add(new SaveText { SaveId = id, Text = content.Text, Segments = content.Segments });
            await db.SaveChangesAsync(ct);
        }

        await tokens.MarkUsedAsync(ct);
        await transaction.CommitAsync(ct);
        SavesLog.Saved(logger, id);
        return (id, true);
    }

    /// <summary>The save of this address, or null.</summary>
    public Task<long?> FindAsync(string canonicalUrl, CancellationToken ct) =>
        db.Saves.Where(s => s.CanonicalUrl == canonicalUrl).Select(s => (long?)s.Id).SingleOrDefaultAsync(ct);

    /// <summary>The popup's Undo: deletes a save while it is at most 10 minutes old.</summary>
    public async Task<bool> UndoAsync(long saveId, CancellationToken ct)
    {
        var oldest = time.GetUtcNow() - _undoWindow;
        var deleted = await db.Saves
            .Where(s => s.Id == saveId && s.SavedAt >= oldest)
            .ExecuteDeleteAsync(ct);
        if (deleted == 0)
        {
            return false;
        }

        SavesLog.Undone(logger, saveId);
        return true;
    }
}
