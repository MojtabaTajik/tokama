using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Tokama.Features.Books.Kindle;
using Tokama.Shared.Email;
using Tokama.Shared.Web;

namespace Tokama.Features.Books.Components.BookCard;

/// <summary>The weekly book's card on the schedule page. Its forms post to <c>/settings/book</c>.</summary>
public sealed class BookCardViewComponent(
    BookStore store, BookPieces pieces, BookCost cost, BookShelf shelf, MailAccounts mail,
    RefusedKindleAddress refused, TimeProvider time) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        var ct = HttpContext.RequestAborted;
        var row = await store.GetAsync(ct);
        var now = time.GetUtcNow();
        int minimum = row?.Minimum ?? BookStore.DefaultMinimum;
        var card = new BookCardModel { On = row is { Enabled: true } };
        var flags = Read();
        IReadOnlyList<BookPiece> counted;
        if (row is { Enabled: true })
        {
            var next = store.NextTime(row, await store.ZoneAsync(ct));
            var book = await pieces.NextAsync(minimum, next, now, ct);
            counted = book.Counted;
            card.SoFar = BookWords.Next(book, minimum).Card;
            (card.Day, card.Minimum) = (row.DayOfWeek, row.Minimum);
            card.Time = row.LocalTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            card.Saved = flags.Saved;
            if (flags.Typed is { } typed)
            {
                ShowTyped(card, typed);
            }

            if (flags.RefusedTime is var (day, chosen))
            {
                (card.Day, card.Minimum, card.Time, card.TimeError) = (day, chosen, "", "Enter a time.");
            }

            var account = await mail.FindAsync(ct);
            ShowKindle(card, new KindleCard(account?.FromAddress, row.KindleAddress, await shelf.HasReadyAsync(ct), "", false, false), flags);
        }
        else
        {
            counted = await pieces.ListAsync(now, ct);
            card.Stopped = flags.Stopped;
            card.SavedAddress = row?.KindleAddress;
        }

        var spent = await cost.SpentAsync(ct);
        var estimate = spent is null ? await cost.SentenceAsync(counted, minimum, ct) : null;
        card.CostText = spent ?? (estimate is null ? "" : estimate + " ") + "After your first book this page shows what yours cost.";
        return View("/Features/Books/Components/BookCard/Default.cshtml", card);
    }

    // All of them on every look, also those this card cannot show: one left behind would turn up on a later visit.
    private Flags Read() => new(
        TempData[BookFlags.Saved] is true,
        TempData[BookFlags.Stopped] is true,
        (TempData[BookFlags.RefusedDay], TempData[BookFlags.RefusedMinimum]) is (int day, int minimum) ? (day, minimum) : null,
        TempData[BookFlags.KindleSaved] is true,
        TempData[BookFlags.KindleSent] is true,
        TempData[BookFlags.KindleLimit] is true,
        TempData[BookFlags.KindleRefused] is true ? refused.Take() : null,
        TempData[BookFlags.KindleChange] is true,
        TempData[BookFlags.KindleOpen] is true,
        TypedInput.Take(TempData, TypedInput.Book));

    /// <summary>The book's form as it stood when another form was pressed. A value that is no number changes nothing.</summary>
    private static void ShowTyped(BookCardModel card, IReadOnlyDictionary<string, StringValues> typed)
    {
        int Number(string name, int saved) =>
            int.TryParse(typed.GetValueOrDefault(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : saved;

        var saved = (card.Day, card.Minimum, card.Time);
        (card.Day, card.Minimum) = (Number("day", card.Day), Number("minimum", card.Minimum));
        card.Time = typed.GetValueOrDefault("time").ToString();
        card.NotSaved = (card.Day, card.Minimum, card.Time) != saved;
    }

    private static void ShowKindle(BookCardModel card, KindleCard kindle, Flags flags)
    {
        if (kindle is { Sender: not null, Address: { } address })
        {
            (card.KindleSaved, card.KindleSent, card.KindleLimit) = (flags.KindleSaved, flags.KindleSent, flags.KindleLimit);
            kindle = flags.KindleChange ? kindle with { Changing = true, Typed = address } : kindle;
        }

        if (kindle.Sender is not null && flags.KindleTyped is { } typed)
        {
            kindle = kindle with { Changing = kindle.Address is not null, Refused = true, Typed = typed };
        }

        card.Kindle = kindle;
        // Also for an address that no book goes to, because there is no mail account to send it with.
        card.KindleOpen = flags.KindleOpen || card.KindleSaved || card.KindleSent || card.KindleLimit || kindle.Changing || kindle.Refused
            || kindle is { Sender: null, Address: not null };
    }

    private sealed record Flags(
        bool Saved, bool Stopped, (int Day, int Minimum)? RefusedTime, bool KindleSaved, bool KindleSent, bool KindleLimit,
        string? KindleTyped, bool KindleChange, bool KindleOpen, IReadOnlyDictionary<string, StringValues>? Typed);
}

public sealed class BookCardModel
{
    public bool On { get; set; }

    public bool Saved { get; set; }

    /// <summary>The form came back with values that are not the saved ones.</summary>
    public bool NotSaved { get; set; }

    /// <summary>The press that turned the book off also stopped a book that was being written. Said once.</summary>
    public bool Stopped { get; set; }

    public string SoFar { get; set; } = "";

    /// <summary>What the reader's books cost; before the first one, the estimate.</summary>
    public string CostText { get; set; } = "";

    public int Day { get; set; }

    public string Time { get; set; } = "";

    public int Minimum { get; set; }

    public string? TimeError { get; set; }

    /// <summary>A stored Kindle address while the book is off, so the Kindle part is not shown: the card names it and can remove it.</summary>
    public string? SavedAddress { get; set; }

    /// <summary>Null while the book is off. Without a sender it only leads to the Notifications page.</summary>
    public KindleCard? Kindle { get; set; }

    /// <summary>The Kindle part has something the reader asked for or must see.</summary>
    public bool KindleOpen { get; set; }

    public bool KindleSaved { get; set; }

    public bool KindleSent { get; set; }

    public bool KindleLimit { get; set; }
}
