using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Features.Books.Kindle;
using Tokama.Shared.Auth;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Email;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Web;

namespace Tokama.Features.Books;

/// <summary>The reader's books. While the book is off it shows what they have, and without a book it leads to the settings.</summary>
public sealed class BooksModel(
    ICurrentUser user, BookShelf shelf, BookStore store, BookPieces pieces, BookRetry retry, KindleStore kindle,
    MailAccounts mail, TimeProvider time) : PageModel
{
    private const string _route = "/saved/books";

    /// <summary>How soon the page checks again while a book is being written.</summary>
    private const string _refreshSeconds = "15";

    private const string _sentFlag = "books.kindle.sent";
    private const string _limitFlag = "books.kindle.limit";

    private int _year;
    private string _zone = "UTC";
    private IReadOnlyDictionary<long, KindleLine> _lines = new Dictionary<long, KindleLine>();

    public bool On { get; private set; }

    public BookNotice? Notice { get; private set; }

    public IReadOnlyList<ShelfBook> Books { get; private set; } = [];

    public int Number { get; private set; }

    public bool HasOlder { get; private set; }

    public long Drawn => PageTime.Drawn(time);

    /// <summary>The book is on, has a Kindle address and there is a mail account, so a failed send can be sent again.</summary>
    public bool CanSend { get; private set; }

    /// <summary>The book is on and there is a mail account, without a Kindle address.</summary>
    public bool OffersKindle { get; private set; }

    public bool Sent { get; private set; }

    /// <summary>The reader has just pressed "Send it again" a fourth time.</summary>
    public bool OverLimit { get; private set; }

    /// <summary>The Kindle line among a book's facts: its last send waits, or was handed over.</summary>
    public string? KindleState(ShelfBook book)
    {
        switch (_lines.GetValueOrDefault(book.Id))
        {
            case { Status: BookSendStatus.Pending }:
                return "Being emailed to your Kindle.";
            case { SentAt: { } at }:
                var local = ScheduleMath.ToLocal(_zone, at);
                return "Emailed to your Kindle on "
                    + local.ToString(local.Year == _year ? "d MMMM 'at' HH:mm" : "d MMMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture);
            default:
                return null;
        }
    }

    /// <summary>Only when the reader can act on it: a book that opens, and a Kindle to send it to.</summary>
    public bool NotSent(ShelfBook book) =>
        CanSend && book.Content is not null && _lines.GetValueOrDefault(book.Id) is { Status: BookSendStatus.Failed };

    /// <summary><c>Sunday 20 December</c>, with the year when it is not this one.</summary>
    public string Date(DateOnly date) =>
        date.ToString(date.Year == _year ? "dddd d MMMM" : "dddd d MMMM yyyy", CultureInfo.InvariantCulture);

    public static string PageHref(int number) => number > 1 ? FormattableString.Invariant($"{_route}?page={number}") : _route;

    // "page" is a route value of Razor Pages itself, so the query's "page" needs its source and another name.
    public async Task<IActionResult> OnGetAsync([FromQuery(Name = "page")] int number, CancellationToken ct)
    {
        var userId = user.UserId;
        var settings = await store.GetAsync(userId, ct);
        var hasReady = await shelf.HasReadyAsync(userId, ct);
        On = settings is { Enabled: true };
        if (!On && !hasReady)
        {
            return LocalRedirect("/settings/book");
        }

        var now = time.GetUtcNow();
        var zone = await store.ZoneAsync(ct);
        _zone = zone;
        _year = ScheduleMath.ToLocal(zone, now).Year;
        Number = Math.Clamp(number, 1, BookShelf.LastPage);
        var books = await shelf.ListAsync(userId, Number, ct);
        HasOlder = books.Count > BookShelf.PageSize && Number < BookShelf.LastPage;
        Books = [.. books.Take(BookShelf.PageSize)];
        if (settings is { Enabled: true })
        {
            var newest = await shelf.NewestAsync(userId, ct);
            Notice = BookNotice.For(
                newest, hasReady, settings, await pieces.NextAsync(userId, settings.Minimum, store.NextTime(settings, zone), now, ct),
                newest is null or { Status: BookStatus.Ready } ? [] : await pieces.OfBookAsync(newest, settings.Minimum, ct),
                await store.EmailsAsync(userId, ct), now, zone);
        }

        _lines = await kindle.LinesAsync(userId, [.. Books.Select(b => b.Id)], ct);
        var connected = On && await mail.FindAsync(ct) is not null;
        CanSend = connected && settings!.KindleAddress is not null;
        OffersKindle = connected && settings!.KindleAddress is null;
        Sent = TempData[_sentFlag] is true;
        OverLimit = TempData[_limitFlag] is true;

        if (Notice is { Kind: BookNoticeKind.Writing or BookNoticeKind.FirstWriting })
        {
            Response.Headers["Refresh"] = _refreshSeconds;
        }

        return Page();
    }

    /// <summary>"Try again now". It names no book: it is always this reader's newest one. Whatever became of it, the page shows it.</summary>
    public async Task<IActionResult> OnPostWriteAsync(CancellationToken ct)
    {
        await retry.AskAsync(user.UserId, ct);
        return LocalRedirect(_route);
    }

    /// <summary>One answer for a book of another reader, an unknown one and one that is not ready: nothing happens.</summary>
    public async Task<IActionResult> OnPostSendAsync(long id, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        switch (await kindle.AskAsync(user.UserId, id, ct))
        {
            case KindleAsk.Waiting:
                TempData[_sentFlag] = true;
                break;
            case KindleAsk.Limit:
                TempData[_limitFlag] = true;
                break;
        }

        return LocalRedirect(_route);
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id, string? drawn, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        // Once the page has moved, the second tap of a double tap lands on the next book, and a deleted one does not come back.
        var waited = PageTime.Waited(time, drawn, PageTime.DoubleTap);
        if (waited is null)
        {
            return LocalRedirect(_route);
        }

        if (waited == false)
        {
            return StatusCode(StatusCodes.Status204NoContent);
        }

        // One answer, whether the book is deleted now, was before, never was or is another reader's: nobody learns which
        // numbers exist. It deletes only the reader's own.
        await shelf.DeleteAsync(user.UserId, id, ct);
        return LocalRedirect(_route);
    }
}
