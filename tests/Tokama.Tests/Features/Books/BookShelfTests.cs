using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tokama.Features.Books;
using Tokama.Features.Books.Epub;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Books;

public sealed class BookShelfTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A ready book with the shared example, from two saves and two picks.</summary>
    private async Task<long> BookAsync(BooksSeed reader)
    {
        long[] ids = [await reader.SaveAsync("one"), await reader.SaveAsync("two"), await reader.PickAsync("three"), await reader.PickAsync("four")];
        await using var context = db.NewContext();
        var book = new Book
        {
            Status = BookStatus.Ready,
            BookDate = new DateOnly(2026, 12, 20),
            CreatedAt = BooksSeed.Now,
            ReadyAt = BooksSeed.Now,
            Title = "A book",
            Cover = BookFiles.Covers[0].Name,
            Content = EpubFileTests.Example(),
        };
        context.Books.Add(book);
        await context.SaveChangesAsync(Ct);
        context.BookSources.AddRange(ids.Select((id, i) => new BookSource
        {
            BookId = book.Id,
            Number = (short)(i + 1),
            Kind = i < 2 ? BookPieceKind.Save : BookPieceKind.Pick,
            SourceId = id,
            Title = $"source {i + 1}",
        }));
        await context.SaveChangesAsync(Ct);
        return book.Id;
    }

    [Fact]
    public async Task A_book_is_listed_downloaded_and_deleted_and_its_pieces_stay_out()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var mine = await BookAsync(reader);
        await using var context = db.NewContext();
        var shelf = new BookShelf(context, NullLogger<BookShelf>.Instance);

        var listed = Assert.Single(await shelf.ListAsync(int.MinValue, Ct));
        Assert.Equal((mine, 2, 2, 2), (listed.Id, listed.Content!.Chapters.Count, listed.Saves, listed.Picks));
        Assert.Empty(await shelf.ListAsync(int.MaxValue, Ct));
        var (file, name) = (await shelf.FileAsync(mine, Ct))!.Value;
        Assert.Equal("tokama-book-2026-12-20.epub", name);
        using (var zip = new ZipArchive(new MemoryStream(file)))
        {
            using var cover = new MemoryStream();
            using (var entry = zip.GetEntry("OEBPS/cover.jpg")!.Open())
            {
                await entry.CopyToAsync(cover, Ct);
            }

            // The book's own title and date on its photo.
            Assert.Equal(
                CoverDrawing.Draw(BookFiles.Cover(BookFiles.Covers[0].Name)!.Jpeg.Span, "A book", new DateOnly(2026, 12, 20)),
                cover.ToArray());
        }

        Assert.True(await shelf.DeleteAsync(mine, Ct));

        Assert.Empty(await shelf.ListAsync(1, Ct));
        Assert.Empty(await new BookPieces(context).ListAsync(BooksSeed.Now, Ct));
    }

    [Fact]
    public void A_cover_that_can_not_be_drawn_is_the_plain_photo_and_the_log_has_no_title()
    {
        using var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        var photo = new EpubCover(new byte[] { 0xFF, 0xD8, 1, 2, 3 }, "a credit");

        var cover = BookShelf.Titled(photo, 7, "A private title", new DateOnly(2026, 12, 20), loggers.CreateLogger<BookShelf>());

        Assert.Same(photo, cover);
        var line = Assert.Single(logs.Lines);
        Assert.Contains(
            "Book 7 has the plain photo as its cover: drawing on it failed with InvalidDataException, inner exception none.",
            line, StringComparison.Ordinal);
        Assert.Contains("CoverDrawing.Draw", line, StringComparison.Ordinal);
        Assert.DoesNotContain("private", line, StringComparison.Ordinal);
    }

    /// <summary>How a library that does not load looks: the cause is inside, and a message could hold anything.</summary>
    [Fact]
    public void The_log_of_a_failed_cover_names_the_cause_and_where_it_was_but_no_message()
    {
        using var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        var failure = Record.Exception(Fail)!;

        ShelfLog.CoverNotDrawn(loggers.CreateLogger<BookShelf>(), 7, failure);

        var line = Assert.Single(logs.Lines);
        Assert.Contains("failed with InvalidOperationException, inner exception DllNotFoundException.", line, StringComparison.Ordinal);
        Assert.Contains(nameof(FailInside), line, StringComparison.Ordinal);
        Assert.DoesNotContain("private", line, StringComparison.Ordinal);

        static void Fail()
        {
            try
            {
                FailInside();
            }
            catch (DllNotFoundException e)
            {
                throw new InvalidOperationException("A private title", e);
            }
        }
    }

    private static void FailInside() => throw new DllNotFoundException("A private title");
}
