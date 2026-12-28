using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Shared.Auth;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;
using Tokama.Shared.Web;

namespace Tokama.Features.Books;

/// <summary>What the next book will be written from, newest first. Only while the book is on.</summary>
public sealed class NextBookModel(ICurrentUser user, BookStore store, BookPieces pieces, TimeProvider time) : PageModel
{
    public string Heading { get; private set; } = "";

    public string Note { get; private set; } = "";

    public IReadOnlyList<NextBookRow> Rows { get; private set; } = [];

    /// <summary>The words of the first chip, for the note under the list; null when no piece leaves before the book.</summary>
    public string? LeavesNote { get; private set; }

    public long Drawn => PageTime.Drawn(time);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var userId = user.UserId;
        var row = await store.GetAsync(userId, ct);
        if (row is not { Enabled: true })
        {
            return LocalRedirect("/settings/book");
        }

        var now = time.GetUtcNow();
        var zone = await store.ZoneAsync(ct);
        var next = store.NextTime(row, zone);
        var book = await pieces.NextAsync(userId, row.Minimum, next, now, ct);
        var all = book.All;
        // The date always stands: it is the day a book can come. Whether it comes is the note's to say.
        (Heading, Note) = (BookWords.BookTime(next, zone), BookWords.Next(book, row.Minimum).Note);

        var soonest = all.FirstOrDefault(p => p.LeavesAt < next);
        LeavesNote = soonest is null ? null : BookWords.Leaves(soonest.LeavesAt, now, zone);
        Rows =
        [
            .. all.Reverse().Select(p => new NextBookRow(
                p.Kind, p.SourceId, p.Title,
                p.Url is not null && WebAddress.TryParse(p.Url, out var url) ? url.AbsoluteUri : null,
                p.Site, p.IsVideo, p.Minutes,
                BookWords.Chosen(p.Kind, p.ChosenAt, now, zone),
                p.LeavesAt < next ? BookWords.Leaves(p.LeavesAt, now, zone) : null)),
        ];
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(BookPieceKind kind, long id, string? drawn, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        // Once the page has moved, the second tap of a double tap lands on the next row, and a piece cannot be put back.
        var waited = PageTime.Waited(time, drawn, PageTime.DoubleTap);
        if (waited is null)
        {
            return LocalRedirect("/saved/next-book");
        }

        if (waited == false)
        {
            return StatusCode(StatusCodes.Status204NoContent);
        }

        return await store.TakeOutAsync(user.UserId, kind, id, ct) ? LocalRedirect("/saved/next-book") : NotFound();
    }
}

public sealed record NextBookRow(
    BookPieceKind Kind, long SourceId, string Title, string? Href, string Site, bool IsVideo, int Minutes, string Chosen, string? Leaves);
