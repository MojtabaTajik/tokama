using Microsoft.EntityFrameworkCore;
using Tokama.Features.Books;
using Tokama.Features.Books.Epub;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Books;

/// <summary>
/// Rows for the visual review of <c>/settings/schedule</c>, <c>/saved/next-book</c>, <c>/saved/books</c> and the offer (see
/// <see cref="ReviewHost"/>). The pieces are the saves of <c>SavesReviewData</c> and one old save, for the "Leaves" chip.
/// <c>TOKAMA_REVIEW_BOOK</c>: unset or <c>on</c>, the book is on; <c>few</c>, on with a minimum of 15; <c>off</c>, never
/// turned on and the offer answered; <c>offer</c>, never answered, so <c>/today</c> shows the offer
/// (with <c>TOKAMA_REVIEW_TODAY=full</c>). For <c>/saved/books</c>, which has three ready books with each of the
/// above: <c>writing</c> and <c>failed</c>, a fourth book in that state; <c>first</c>, the first book being written;
/// <c>none</c>, on and no book yet. <c>TOKAMA_REVIEW_KINDLE=on</c> adds a Kindle address, a send that failed for the
/// newest ready book and one that was sent for the book before it.
/// </summary>
internal static class BooksReviewData
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    public static async Task InsertAsync(string connectionString, string state = "on", bool kindle = false)
    {
        await using var db = new TokamaDbContext(TestDb.Options(connectionString));
        var ct = CancellationToken.None;

        var old = new Save
        {
            Url = "https://warmhome.example/smart-meter",
            CanonicalUrl = "https://warmhome.example/smart-meter",
            Title = "What a smart meter can and can’t tell you",
            ReadMinutes = 11,
            SavedAt = _now.AddDays(-26),
        };
        db.Saves.Add(old);
        await db.SaveChangesAsync(ct);
        db.SaveTexts.Add(new SaveText { SaveId = old.Id, Text = "sample text" });

        if (state != "offer")
        {
            var on = state != "off";
            db.BookSettings.Add(new BookSettings
            {
                Enabled = on,
                DayOfWeek = 7,
                LocalTime = new TimeOnly(7, 0),
                Minimum = (short)(state == "few" ? 15 : 5),
                OfferedAt = _now,
                // A failed book is tried again the next morning.
                Retrying = state == "failed",
                LastBookDay = state == "failed" ? new DateOnly(2026, 12, 20) : null,
                NextAt = on ? new DateTimeOffset(2026, 12, state == "failed" ? 22 : 27, 6, 0, 0, TimeSpan.Zero) : null,
            });
        }

        await db.SaveChangesAsync(ct);

        if (state is not ("offer" or "none" or "first"))
        {
            await ReadyAsync(db, new DateOnly(2026, 12, 6), "Draughts, hill repeats and one very good soup",
                ["Where the draught comes from", "Hill repeats without the knees", "A soup that forgives"], saves: 4, picks: 2);
            await ReadyAsync(db, new DateOnly(2026, 12, 13), "A recall, a marathon plan and the case for a cold frame",
                ["What the recall covers", "Sixteen weeks, four runs", "Glass, straw and a lid", "The tyre that leaks slowly", "Rye at home"],
                saves: 7, picks: 5);
            await ReadyAsync(db, new DateOnly(2026, 12, state is "writing" or "failed" ? 14 : 20), "Warm houses, worn shoes and a slow loaf",
                ["What a heat pump costs in a cold week", "Insulation first, or the pump first?", "The shoe that was cut in half", "A loaf that waits in the fridge"],
                saves: 2, picks: 1, filled: 2);
        }

        if (state is "writing" or "first" or "failed")
        {
            var failed = state == "failed";
            db.Books.Add(new Book
            {
                Status = failed ? BookStatus.Failed : BookStatus.Writing,
                DueAt = _now,
                BookDate = new DateOnly(2026, 12, 20),
                CreatedAt = _now,
                Attempts = 1,
                Problem = failed ? "ai_overloaded" : null,
                Content = failed ? null : new BookContent([.. Enumerable.Range(1, 4).Select(i => new BookChapter($"Chapter {i}", 0, [], []))]).ToJson(),
            });
            await db.SaveChangesAsync(ct);
        }

        if (kindle)
        {
            await db.BookSettings.ExecuteUpdateAsync(u => u.SetProperty(s => s.KindleAddress, "ada_47@kindle.com"), ct);
            // Without a mail account there is no Kindle card. Nothing listens on the port.
            if (!await db.MailAccounts.AnyAsync(ct))
            {
                db.MailAccounts.Add(TestMail.Account());
            }

            var ready = await db.Books.Where(b => b.Status == BookStatus.Ready).OrderByDescending(b => b.Id).Take(2).ToListAsync(ct);
            db.BookSends.AddRange(ready.Select((b, i) => new BookSend
            {
                BookId = b.Id,
                Kind = BookSendKind.Book,
                Status = i == 0 ? BookSendStatus.Failed : BookSendStatus.Sent,
                NextAttemptAt = b.CreatedAt,
                CreatedAt = b.CreatedAt,
                SentAt = i == 0 ? null : b.CreatedAt,
                LastError = i == 0 ? "refused" : null,
            }));
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task ReadyAsync(
        TokamaDbContext db, DateOnly date, string title, string[] chapters, int saves, int picks, int filled = 0)
    {
        var content = new BookContent([.. chapters.Select((c, i) => new BookChapter(c, 1500 - (i * 150),
            [new BookBlock(Text: "You saved two pieces that disagree about one number.", Sources: [1])], []))]);
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(6, 4)), TimeSpan.Zero);
        var book = new Book
        {
            Status = BookStatus.Ready,
            DueAt = at,
            BookDate = date,
            CreatedAt = at,
            ReadyAt = at,
            Title = title,
            Cover = BookFiles.Covers[0].Name,
            Content = content.ToJson(),
        };
        db.Books.Add(book);
        await db.SaveChangesAsync(CancellationToken.None);
        db.BookSources.AddRange(Enumerable.Range(1, saves + picks + filled).Select(n => new BookSource
        {
            BookId = book.Id,
            Number = (short)n,
            Kind = n <= saves ? BookPieceKind.Save : BookPieceKind.Pick,
            SourceId = (book.Id * 1000) + n,
            Title = $"Source {n}",
            Url = "https://warmhome.example/a",
            Site = "warmhome.example",
            Filled = n > saves + picks,
        }));
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
