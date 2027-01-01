using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tokama.Features.Saves.DigestNote;
using Tokama.Shared.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Saves;

/// <summary>
/// A page of one list. <c>Any</c> says whether there is a save in either list; <c>Key</c> is the API key's state,
/// null when none is saved.
/// </summary>
public sealed record SavedPage(IReadOnlyList<SavedRow> Rows, int Number, int Last, bool Any, ReaderKey? Key);

public sealed record SavedTranscript(SavedRow Save, bool Archived, IReadOnlyList<(int Seconds, string Text)> Pieces);

/// <summary>What the pages read and change of the saves.</summary>
public sealed class SavedLibrary(
    TokamaDbContext db, TimeProvider time, NoteBudget notes, IOptions<SavesOptions> options, IEnumerable<ISaveBooks> books)
{
    public const int PageSize = 50;

    /// <summary>How often one failed note can be asked for again.</summary>
    public const int MaxRetries = 3;

    private const int _todayMax = 10;
    private static readonly TimeSpan _firstDigestReach = TimeSpan.FromDays(7);

    /// <summary>
    /// Newest first. A page number outside the list gives the nearest page. With <paramref name="show"/>, a save of
    /// this list, the page is the one that has it.
    /// </summary>
    public async Task<SavedPage> ListAsync(bool archived, int number, CancellationToken ct, long? show = null)
    {
        if (show is { } id
            && await db.Saves.Where(s => s.Id == id && (s.ArchivedAt != null) == archived)
                .Select(s => (DateTimeOffset?)s.SavedAt).SingleOrDefaultAsync(ct) is { } savedAt)
        {
            var newer = await db.Saves.CountAsync(
                s => (s.ArchivedAt != null) == archived && (s.SavedAt > savedAt || (s.SavedAt == savedAt && s.Id > id)), ct);
            number = (newer / PageSize) + 1;
        }

        var list = db.Saves.Where(s => (s.ArchivedAt != null) == archived);
        var count = await list.CountAsync(ct);
        var last = Math.Max(1, (count + PageSize - 1) / PageSize);
        number = Math.Clamp(number, 1, last);

        var rows = await RowsAsync(Newest(list).Skip((number - 1) * PageSize).Take(PageSize), underDigest: false, ct);
        if (books.SingleOrDefault() is { } shelf)
        {
            var inBooks = await shelf.FindAsync([.. rows.Select(r => r.Id)], ct);
            rows = [.. rows.Select(r => r with { Book = inBooks.GetValueOrDefault(r.Id) })];
        }

        var key = await db.ApiKeys
            .Select(k => new ReaderKey(k.Status, k.InvalidReason))
            .SingleOrDefaultAsync(ct);

        return new SavedPage(rows, number, last, count > 0 || await db.Saves.AnyAsync(ct), key);
    }

    /// <summary>
    /// The saves of "Saved by you": made after the start of the ok digest before the one on the page, and not after the
    /// start of that one; the 7 days before it when there is none before. <c>UnderDigest</c> says that the page shows an
    /// ok digest, so every one of these saves has its note or gets it now.
    /// </summary>
    public async Task<(IReadOnlyList<SavedRow> Rows, bool UnderDigest)> TodayAsync(CancellationToken ct)
    {
        var runs = db.Digests.OrderByDescending(d => d.StartedAt).ThenByDescending(d => d.Id);
        var ok = await runs.Where(d => d.Status == DigestStatus.Ok).Select(d => d.StartedAt).Take(2).ToListAsync(ct);
        // The page shows the newest ok digest; without any, the newest run.
        var shown = ok.Count > 0 ? ok[0] : await runs.Select(d => (DateTimeOffset?)d.StartedAt).FirstOrDefaultAsync(ct);
        if (shown is not { } until)
        {
            return ([], false);
        }

        var after = ok.Count > 1 ? ok[1] : until - _firstDigestReach;
        var saves = db.Saves.Where(s => s.ArchivedAt == null && s.SavedAt > after && s.SavedAt <= until);
        return (await RowsAsync(Newest(saves).Take(_todayMax), underDigest: ok.Count > 0, ct), ok.Count > 0);
    }

    /// <summary>A saved episode's transcript. Null for another save and once the text is deleted.</summary>
    public async Task<SavedTranscript?> TranscriptAsync(long saveId, CancellationToken ct)
    {
        var row = await (
            from s in db.Saves
            join t in db.SaveTexts on s.Id equals t.SaveId
            where s.Id == saveId && s.Kind == SaveKind.Episode
            select new { s.Id, s.Url, s.Title, s.ReadMinutes, s.Truncated, s.ArchivedAt, t.Text, t.Segments }).SingleOrDefaultAsync(ct);
        return row is null
            ? null
            : new SavedTranscript(
                new SavedRow(row.Id, row.Url, row.Title, SaveKind.Episode, row.ReadMinutes, row.Truncated, HasText: true, Note: null),
                row.ArchivedAt is not null,
                QuoteTime.Pieces(row.Text, QuoteTime.Starts(row.Segments)));
    }

    /// <summary>
    /// Queues a failed note again, while its text is there, the key works and at most <see cref="MaxRetries"/>
    /// times; otherwise nothing changes. False when there is no such save.
    /// </summary>
    public async Task<bool> WriteAgainAsync(long saveId, CancellationToken ct)
    {
        DateTimeOffset? now = time.GetUtcNow();
        // One statement: two clicks cannot queue it twice.
        var queued = await db.SaveDigestNotes
            .Where(n => n.SaveId == saveId && n.Status == SaveNoteStatus.Failed && n.Retries < MaxRetries
                && db.SaveTexts.Any(t => t.SaveId == n.SaveId)
                // A page can be stale: a press without a working key costs none of the retries.
                && db.ApiKeys.Any(k => k.Status == ApiKeyStatus.Valid))
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(n => n.Status, SaveNoteStatus.Pending)
                    .SetProperty(n => n.DueAt, now)
                    .SetProperty(n => n.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(n => n.Attempts, (short)0)
                    .SetProperty(n => n.ErrorKind, (string?)null)
                    .SetProperty(n => n.Retries, n => (short)(n.Retries + 1)),
                ct);
        return queued > 0 || await db.Saves.AnyAsync(s => s.Id == saveId, ct);
    }

    /// <summary>What to ask before this save is archived; null when it is archived at once.</summary>
    public async Task<string?> ArchiveQuestionAsync(long saveId, CancellationToken ct) =>
        books.SingleOrDefault() is { } shelf ? await shelf.ArchiveQuestionAsync(saveId, ct) : null;

    /// <summary>
    /// False when there is no such save. An archived save keeps its first time: a press from a page that is out of date
    /// must not take it out of a book that was chosen since.
    /// </summary>
    public async Task<bool> ArchiveAsync(long saveId, bool archived, CancellationToken ct)
    {
        DateTimeOffset? now = time.GetUtcNow();
        return await db.Saves
            .Where(s => s.Id == saveId)
            .ExecuteUpdateAsync(
                update => update.SetProperty(s => s.ArchivedAt, s => archived ? s.ArchivedAt ?? now : null), ct) > 0;
    }

    /// <summary>Deletes an archived save and its text. False when there is no such save in the archive.</summary>
    public async Task<bool> DeleteAsync(long saveId, CancellationToken ct) =>
        await db.Saves.Where(s => s.Id == saveId && s.ArchivedAt != null).ExecuteDeleteAsync(ct) > 0;

    private static IQueryable<Save> Newest(IQueryable<Save> saves) =>
        saves.OrderByDescending(s => s.SavedAt).ThenByDescending(s => s.Id);

    // underDigest: a save without a note says that it is being written, so it can wait like a pending one.
    private async Task<List<SavedRow>> RowsAsync(IQueryable<Save> saves, bool underDigest, CancellationToken ct)
    {
        var rows = await saves
            .Select(s => new SavedRow(
                s.Id, s.Url, s.Title, s.Kind, s.ReadMinutes, s.Truncated,
                db.SaveTexts.Any(t => t.SaveId == s.Id),
                db.SaveDigestNotes
                    .Where(n => n.SaveId == s.Id)
                    .Select(n => new SavedNote(
                        n.Status, n.ErrorKind, n.Summary, n.Points, n.Verdict, n.VerdictWhy, n.Retries, n.LockedUntil))
                    .FirstOrDefault()))
            .ToListAsync(ct);

        var now = time.GetUtcNow();
        var waiting = await notes.FreeAsync(ct) == 0 ? WaitingLine(options.Value.NotesPerDay) : null;
        return
        [
            .. rows.Select(row => row.Note switch
            {
                // The text was deleted before the note's turn: the row says what the worker is going to store.
                { Status: SaveNoteStatus.Pending } note when !row.HasText =>
                    row with { Note = note with { Status = SaveNoteStatus.Failed, ErrorKind = SaveDigestNote.TextRemoved } },
                { Status: SaveNoteStatus.Pending } note when !(note.LockedUntil > now) => row with { Waiting = waiting },
                null when underDigest && row.HasText => row with { Waiting = waiting },
                _ => row,
            }),
        ];
    }

    private static string WaitingLine(int perDay) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Its summary is waiting. Tokama writes up to {perDay} {(perDay == 1 ? "summary" : "summaries")} a day.");
}
