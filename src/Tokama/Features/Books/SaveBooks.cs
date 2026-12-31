using Microsoft.EntityFrameworkCore;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Books;

internal sealed class SaveBooks(TokamaDbContext db, BookStore store, BookPieces pieces, TimeProvider time) : ISaveBooks
{
    public async Task<string?> ArchiveQuestionAsync(long saveId, CancellationToken ct)
    {
        if (await store.GetAsync(ct) is not { Enabled: true } settings)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var zone = await store.ZoneAsync(ct);
        var next = store.NextTime(settings, zone);
        bool IsIt(BookPiece piece) => piece.Kind == BookPieceKind.Save && piece.SourceId == saveId;

        // As "Next book" lists it, and still there on that day.
        if (!(await pieces.ListAsync(now, ct)).Any(p => IsIt(p) && p.LeavesAt >= next))
        {
            return null;
        }

        // A book being written, or waiting for its next try, keeps what it took: archiving changes nothing for this page.
        var newest = await db.Books.AsNoTracking().OrderByDescending(b => b.Id).FirstOrDefaultAsync(ct);
        var underWay = newest is { Status: BookStatus.Writing } || (newest is { Status: BookStatus.Failed } && settings.Retrying);
        if (underWay && (await pieces.OfBookAsync(newest!, settings.Minimum, ct)).Any(IsIt))
        {
            return null;
        }

        return BookWords.ArchiveQuestion(BookDay.Date(zone, next), BookDay.Date(zone, now));
    }

    public async Task<IReadOnlyDictionary<long, SaveBook>> FindAsync(long[] saveIds, CancellationToken ct)
    {
        var found = new Dictionary<long, SaveBook>();

        // All sources of the books that used one of these saves: a book's content reads only with all its numbers.
        var sources = await db.BookSources
            .Where(s => db.BookSources.Any(o => o.BookId == s.BookId && o.Kind == BookPieceKind.Save && saveIds.Contains(o.SourceId)))
            .Select(s => new { s.BookId, s.Number, s.Kind, s.SourceId })
            .ToListAsync(ct);
        if (sources.Count == 0)
        {
            return found;
        }

        var ids = sources.Select(s => s.BookId).Distinct().ToList();
        var books = await db.Books
            .Where(b => ids.Contains(b.Id) && b.Status == BookStatus.Ready)
            .Select(b => new { b.Id, b.BookDate, b.Content })
            .ToListAsync(ct);
        var year = ScheduleMath.ToLocal(await store.ZoneAsync(ct), time.GetUtcNow()).Year;
        foreach (var book in books)
        {
            var all = sources.Where(s => s.BookId == book.Id).ToList();
            var content = StoredContent.TryRead(book.Content, all.Select(s => (int)s.Number).ToHashSet());

            // The numbers the book wrote from. A damaged book does not tell, so it gets the plain words.
            var written = content?.Chapters
                .SelectMany(c => c.Blocks)
                .SelectMany(b => b.Sources ?? (b.Source is { } one ? [one] : []))
                .ToHashSet();
            foreach (var source in all.Where(s => s.Kind == BookPieceKind.Save && saveIds.Contains(s.SourceId)))
            {
                var onlyListed = written is not null && !written.Contains(source.Number);
                found[source.SourceId] = new SaveBook(
                    BookWords.InBook(book.BookDate, year, onlyListed), BooksModel.BookHref(book.Id));
            }
        }

        return found;
    }
}
