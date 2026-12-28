using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Features.Books.Kindle;
using Tokama.Shared.Auth;
using Tokama.Shared.Email;

namespace Tokama.Features.Books;

/// <summary>
/// The weekly book's settings, and where the offer on <c>/today</c> posts. The offer and the off state send only the
/// button's name, so the buttons are read before the form's fields are checked.
/// </summary>
public sealed class IndexModel(
    ICurrentUser user, BookStore store, BookPieces pieces, BookCost cost, KindleStore kindleStore, BookShelf shelf,
    MailAccounts mail, TimeProvider time) : PageModel
{
    private const string _route = "/settings/book";
    private const string _savedFlag = "book.saved";
    private const string _stoppedFlag = "book.stopped";
    private const string _kindleRoute = _route + "#kindle";
    private const string _kindleSavedFlag = "book.kindle.saved";
    private const string _kindleSentFlag = "book.kindle.sent";
    private const string _kindleLimitFlag = "book.kindle.limit";

    [BindProperty]
    public int? Day { get; set; }

    [BindProperty]
    public string? Time { get; set; }

    [BindProperty]
    public int? Minimum { get; set; }

    [BindProperty(Name = "on")]
    public string? TurnOn { get; set; }

    [BindProperty]
    public string? Later { get; set; }

    [BindProperty]
    public string? Off { get; set; }

    public bool On { get; private set; }

    public bool Saved { get; private set; }

    public string NextBook { get; private set; } = "";

    public string SoFar { get; private set; } = "";

    public string? Estimate { get; private set; }

    /// <summary>What the reader's books cost. Once there is one, it takes the place of the estimate.</summary>
    public string? Spent { get; private set; }

    /// <summary>The press that turned the book off also stopped a book that was being written. Said once.</summary>
    public bool Stopped { get; private set; }

    public string Zone { get; private set; } = "UTC";

    public int ShownDay { get; private set; }

    public string ShownTime { get; private set; } = "";

    public int ShownMinimum { get; private set; }

    public string? TimeError { get; private set; }

    /// <summary>A stored Kindle address while the book is off, so the card is not shown: the page names it and can remove it.</summary>
    public string? SavedAddress { get; private set; }

    /// <summary>Null while the book is off. Without a sender the card only leads to the Email page.</summary>
    public KindleCard? Kindle { get; private set; }

    public bool KindleSaved { get; private set; }

    public bool KindleSent { get; private set; }

    public bool KindleLimit { get; private set; }

    public async Task OnGetAsync([FromQuery] string? kindle, CancellationToken ct)
    {
        await ShowAsync(ct);
        Saved = On && TempData[_savedFlag] is true;
        Stopped = TempData[_stoppedFlag] is true && !On;
        if (Kindle is { Sender: not null, Address: { } address })
        {
            KindleSaved = TempData[_kindleSavedFlag] is true;
            KindleSent = TempData[_kindleSentFlag] is true;
            KindleLimit = TempData[_kindleLimitFlag] is true;
            Kindle = kindle == "change" ? Kindle with { Changing = true, Typed = address } : Kindle;
        }
    }

    public async Task<IActionResult> OnPostKindleAsync(string? address, CancellationToken ct)
    {
        if (KindleAddress.Read(address) is { } read)
        {
            if (await kindleStore.SetAddressAsync(user.UserId, read, ct))
            {
                TempData[_kindleSavedFlag] = true;
            }

            return LocalRedirect(_kindleRoute);
        }

        await ShowAsync(ct);
        if (Kindle?.Sender is null)
        {
            return LocalRedirect(_route);
        }

        Kindle = Kindle with { Changing = Kindle.Address is not null, Refused = true, Typed = address ?? "" };
        return Page();
    }

    public async Task<IActionResult> OnPostKindleSendAsync(CancellationToken ct)
    {
        switch (await kindleStore.AskAsync(user.UserId, null, ct))
        {
            case KindleAsk.Waiting:
                TempData[_kindleSentFlag] = true;
                break;
            case KindleAsk.Limit:
                TempData[_kindleLimitFlag] = true;
                break;
        }

        return LocalRedirect(_kindleRoute);
    }

    /// <summary>Also without a mail account: a page that is still open can take the address away.</summary>
    public async Task<IActionResult> OnPostKindleStopAsync(CancellationToken ct)
    {
        await kindleStore.SetAddressAsync(user.UserId, null, ct);
        return LocalRedirect(_kindleRoute);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var userId = user.UserId;
        if (TurnOn is not null)
        {
            await store.TurnOnAsync(userId, ct);
            return LocalRedirect(_route);
        }

        if (Later is not null)
        {
            await store.DeclineAsync(userId, ct);
            return LocalRedirect("/today");
        }

        if (Off is not null)
        {
            if (await store.TurnOffAsync(userId, ct))
            {
                TempData[_stoppedFlag] = true;
            }

            return LocalRedirect(_route);
        }

        // The form cannot send these: its day is a list and its minimum one of four radios.
        if (!ModelState.IsValid || Day is not (>= 1 and <= 7) || Minimum is not (3 or 5 or 10 or 15))
        {
            return BadRequest();
        }

        if (!TimeOnly.TryParseExact(Time, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            || at.Second != 0)
        {
            await ShowAsync(ct);
            (ShownDay, ShownTime, ShownMinimum) = (Day.Value, Time ?? "", Minimum.Value);
            TimeError = "Enter a time.";
            return Page();
        }

        if (await store.SaveAsync(userId, (short)Day.Value, at, (short)Minimum.Value, ct))
        {
            TempData[_savedFlag] = true;
        }

        return LocalRedirect(_route);
    }

    private async Task ShowAsync(CancellationToken ct)
    {
        var userId = user.UserId;
        var row = await store.GetAsync(userId, ct);
        var now = time.GetUtcNow();
        IReadOnlyList<BookPiece> counted;
        int minimum = row?.Minimum ?? BookStore.DefaultMinimum;
        if (row is { Enabled: true })
        {
            On = true;
            Zone = await store.ZoneAsync(ct);
            var next = store.NextTime(row, Zone);
            var book = await pieces.NextAsync(userId, minimum, next, now, ct);
            (NextBook, SoFar) = (BookWords.BookTime(next, Zone), BookWords.Next(book, minimum).Card);
            counted = book.Counted;
            (ShownDay, ShownMinimum) = (row.DayOfWeek, row.Minimum);
            ShownTime = row.LocalTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            var account = await mail.FindAsync(ct);
            Kindle = new KindleCard(account?.FromAddress, row.KindleAddress, await shelf.HasReadyAsync(userId, ct), "", false, false);
        }
        else
        {
            counted = await pieces.ListAsync(userId, now, ct);
        }

        SavedAddress = Kindle is null ? row?.KindleAddress : null;

        Spent = await cost.SpentAsync(userId, ct);
        Estimate = Spent is null ? await cost.SentenceAsync(counted, minimum, ct) : null;
    }
}
