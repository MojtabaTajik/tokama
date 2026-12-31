using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Features.Books.Epub;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Books;

/// <summary>A ready book in the list.</summary>
/// <param name="Picks">Those the reader marked Worth it.</param>
/// <param name="Filled">The picks Tokama added.</param>
/// <param name="Content">Null for a damaged book: it can be deleted, not opened.</param>
public sealed record ShelfBook(long Id, DateOnly Date, string Title, BookContent? Content, int Saves, int Picks, int Filled);

/// <summary>The books: the list, the file and the delete.</summary>
public sealed class BookShelf(TokamaDbContext db, ILogger<BookShelf> logger)
{
    public const int PageSize = 20;

    /// <summary>A much larger page number would make a negative offset.</summary>
    public const int LastPage = 10_000;

    /// <summary>Newest first; one more than a page when there is a next one.</summary>
    public async Task<List<ShelfBook>> ListAsync(int page, CancellationToken ct)
    {
        var rows = await Ready()
            .OrderByDescending(b => b.Id)
            .Skip((Math.Clamp(page, 1, LastPage) - 1) * PageSize).Take(PageSize + 1)
            .Select(b => new { b.Id, b.BookDate, b.Title, b.ReadyAt, b.Content })
            .ToListAsync(ct);
        var ids = rows.Select(b => b.Id).ToList();
        var sources = (await db.BookSources.Where(s => ids.Contains(s.BookId))
                .Select(s => new { s.BookId, s.Number, s.Kind, s.Filled }).ToListAsync(ct))
            .ToLookup(s => s.BookId);
        return
        [
            .. rows.Select(b => new ShelfBook(
                b.Id, b.BookDate, b.Title ?? "",
                Open(b.Id, b.Title, b.ReadyAt, b.Content, sources[b.Id].Select(s => (int)s.Number).ToHashSet()),
                sources[b.Id].Count(s => s.Kind == BookPieceKind.Save), sources[b.Id].Count(s => s.Kind == BookPieceKind.Pick && !s.Filled),
                sources[b.Id].Count(s => s.Filled))),
        ];
    }

    /// <summary>The page of the list that shows this book; null when it is not a ready book.</summary>
    public async Task<int?> PageOfAsync(long bookId, CancellationToken ct) =>
        await Ready().AnyAsync(b => b.Id == bookId, ct)
            ? (await Ready().CountAsync(b => b.Id > bookId, ct) / PageSize) + 1
            : null;

    public Task<bool> HasReadyAsync(CancellationToken ct) => Ready().AnyAsync(ct);

    /// <summary>The newest book, ready or not.</summary>
    public async Task<Book?> NewestAsync(CancellationToken ct)
    {
        var book = await db.Books.AsNoTracking().OrderByDescending(b => b.Id).FirstOrDefaultAsync(ct);
        if (book is { Status: BookStatus.Writing, Content: not null } && StoredContent.TryRead(book.Content, new HashSet<int>()) is null)
        {
            ShelfLog.Damaged(logger, book.Id);
        }

        return book;
    }

    /// <summary>The title and the chapters; null when it is not a ready book, or a damaged one.</summary>
    public async Task<(string Title, BookContent Content)?> OpenAsync(long bookId, CancellationToken ct)
    {
        if (await Ready().AsNoTracking().SingleOrDefaultAsync(b => b.Id == bookId, ct) is not { } book)
        {
            return null;
        }

        var sources = await db.BookSources.Where(s => s.BookId == bookId).Select(s => (int)s.Number).ToListAsync(ct);
        return Open(book.Id, book.Title, book.ReadyAt, book.Content, sources.ToHashSet()) is { } content ? (book.Title!, content) : null;
    }

    /// <summary>The file and its name; null when it is not a ready book, or a damaged one.</summary>
    public async Task<(byte[] File, string Name)?> FileAsync(long bookId, CancellationToken ct)
    {
        if (await Ready().AsNoTracking().SingleOrDefaultAsync(b => b.Id == bookId, ct) is not { } book)
        {
            return null;
        }

        var sources = await db.BookSources.AsNoTracking().Where(s => s.BookId == bookId).OrderBy(s => s.Number).ToListAsync(ct);
        if (Open(book.Id, book.Title, book.ReadyAt, book.Content, sources.Select(s => (int)s.Number).ToHashSet()) is not { } content)
        {
            return null;
        }

        var cover = BookFiles.Cover(book.Cover);
        if (cover is null && book.Cover is not null)
        {
            ShelfLog.CoverMissing(logger, book.Id);
        }

        if (cover is not null)
        {
            cover = Titled(cover, book.Id, book.Title!, book.BookDate, logger);
        }

        var file = EpubFile.Build(new EpubBook(
            book.Id, book.Title!, book.Opening, book.BookDate, book.ReadyAt!.Value, content, sources, cover));
        return (file, $"tokama-book-{book.BookDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.epub");
    }

    /// <summary>Deletes a ready book. Its pieces stay out of every later one. False when there is no such ready book.</summary>
    public async Task<bool> DeleteAsync(long bookId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO book_exclusions (kind, source_id)
            SELECT s.kind, s.source_id
            FROM books b
            JOIN book_sources s ON s.book_id = b.id
            WHERE b.id = {bookId} AND b.status = 'ready'
            ON CONFLICT DO NOTHING
            """,
            ct);
        var deleted = await Ready().Where(b => b.Id == bookId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted > 0;
    }

    /// <summary>The photo with the title and the date on it. A cover never stops a book: the plain photo stands in.</summary>
    internal static EpubCover Titled(EpubCover photo, long bookId, string title, DateOnly date, ILogger logger)
    {
        try
        {
            return photo with { Jpeg = CoverDrawing.Draw(photo.Jpeg.Span, title, date) };
        }
        catch (Exception e)
        {
            ShelfLog.CoverNotDrawn(logger, bookId, e);
            return photo;
        }
    }

    private BookContent? Open(long bookId, string? title, DateTimeOffset? readyAt, string? json, IReadOnlySet<int> sources)
    {
        var content = title is null || readyAt is null ? null : StoredContent.TryRead(json, sources);
        if (content is null)
        {
            ShelfLog.Damaged(logger, bookId);
        }

        return content;
    }

    private IQueryable<Book> Ready() => db.Books.Where(b => b.Status == BookStatus.Ready);
}
