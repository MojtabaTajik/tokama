using System.Globalization;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Books;

/// <summary>The words that more than one place says, and the date and time words by the calendar days of the reader's zone.</summary>
internal static class BookWords
{
    /// <summary><c>Sunday 27 December, about 07:00</c></summary>
    public static string BookTime(DateTimeOffset next, string zone) =>
        ScheduleMath.ToLocal(zone, next).ToString("dddd d MMMM, 'about' HH:mm", CultureInfo.InvariantCulture);

    /// <summary><c>Saved today</c>, <c>Saved on Wednesday</c>, <c>Worth it, 5 days ago</c></summary>
    public static string Chosen(BookPieceKind kind, DateTimeOffset at, DateTimeOffset now, string zone)
    {
        var day = Day(at, zone);
        var ago = Day(now, zone).DayNumber - day.DayNumber;
        var when = ago switch
        {
            <= 0 => "today",
            1 => "yesterday",
            <= 4 => "on " + Weekday(day),
            _ => FormattableString.Invariant($"{ago} days ago"),
        };
        return (kind == BookPieceKind.Save ? "Saved " : "Worth it, ") + when;
    }

    /// <summary><c>Leaves today</c>, <c>Leaves on Wednesday</c>. For a piece that leaves within a week.</summary>
    public static string Leaves(DateTimeOffset leaves, DateTimeOffset now, string zone)
    {
        var day = Day(leaves, zone);
        return (day.DayNumber - Day(now, zone).DayNumber) switch
        {
            <= 0 => "Leaves today",
            1 => "Leaves tomorrow",
            _ => "Leaves on " + Weekday(day),
        };
    }

    /// <summary><c>20 December</c>, with the year when it is not this one.</summary>
    public static string Date(DateOnly date, int thisYear) =>
        date.ToString(date.Year == thisYear ? "d MMMM" : "d MMMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>On a save's card: <c>In your book of 20 December</c>.</summary>
    public static string InBook(DateOnly date, int thisYear, bool onlyListed) =>
        $"{(onlyListed ? "Only listed in" : "In")} your book of {Date(date, thisYear)}";

    /// <summary>Under "Archive this page?". A week ahead or more, a weekday would name the wrong day.</summary>
    public static string ArchiveQuestion(DateOnly book, DateOnly today)
    {
        var which = (book.DayNumber - today.DayNumber) switch
        {
            <= 0 => "today’s",
            < 7 => $"this {Weekday(book)}’s",
            _ => "your next",
        };
        return $"It won’t go into {which} book. Move it back before then and it’s in again.";
    }

    public static string Count(int count, string one, string many) =>
        FormattableString.Invariant($"{count} {(count == 1 ? one : many)}");

    /// <summary><c>from 2 saves and 1 pick you marked Worth it, and 2 picked by Tokama</c>, without a kind that has none.</summary>
    public static string From(int saves, int picks, int filled) => (saves + picks, filled) switch
    {
        (_, 0) => "from " + Own(saves, picks),
        (0, _) => $"from {Count(filled, "piece", "pieces")} picked by Tokama",
        _ => FormattableString.Invariant($"from {Own(saves, picks)}, and {filled} picked by Tokama"),
    };

    /// <summary><c>5 saves and 4 picks you marked Worth it</c>, without a kind that has none.</summary>
    private static string Own(int saves, int picks) => (saves, picks) switch
    {
        (_, 0) => Count(saves, "save", "saves"),
        (0, _) => $"{Count(picks, "pick", "picks")} you marked Worth it",
        _ => $"{Count(saves, "save", "saves")} and {Count(picks, "pick", "picks")} you marked Worth it",
    };

    /// <summary>The paragraph on the last page of a book that picks filled up.</summary>
    public static string Filled(int filled) =>
        "This week had fewer pieces of your own than your book needs, so Tokama added "
        + (filled == 1
            ? "the best pick from your digests. It is"
            : FormattableString.Invariant($"{filled} of the best picks from your digests. They are"))
        + " marked “picked by Tokama” in the sources.";

    /// <summary>What stands under the date on "Next book" (<c>Note</c>) and on the settings card (<c>Card</c>).</summary>
    public static (string Note, string Card) Next(NextBookPieces pieces, int minimum)
    {
        const string needs = "A book needs 2 of your own";
        const string how = "save a page or mark a pick Worth it. Tokama adds the best picks from your digests for the rest.";
        var own = pieces.Counted;
        if (own.Count == 0)
        {
            // A listed piece that leaves before that day is not counted, so "none yet" would be wrong above its row.
            var none = pieces.All.Count == 0 ? "No pieces yet." : "No piece stays until that day.";
            return ($"{none} {needs} by then: {how}", $"No pieces yet. {needs}.");
        }

        var saves = own.Count(p => p.Kind == BookPieceKind.Save);
        var soFar = Count(own.Count, "piece", "pieces") + " so far";
        var list = Own(saves, own.Count - saves);
        if (own.Count == 1)
        {
            return ($"{soFar}: {list}. {needs} by then: {how}", $"{soFar}. {needs}.");
        }

        if (own.All(p => p.IsPointer))
        {
            return (
                $"{soFar}: {list}. None of them has enough text to write from, so a book needs one more piece that has: save a page or mark a pick Worth it.",
                $"{soFar}, none with enough text for a book.");
        }

        if (own.Count >= minimum)
        {
            return ($"{soFar}: {list}.", $"{soFar}.");
        }

        if (pieces.Fill(minimum) is > 0 and var fill)
        {
            var adds = fill == 1 ? "its best pick" : FormattableString.Invariant($"its {fill} best picks");
            return (
                $"{soFar}: {list}. Tokama adds {adds} from your digests, marked “picked by Tokama”.",
                $"{soFar}, and Tokama adds {Count(fill, "pick", "picks")}.");
        }

        var of = FormattableString.Invariant($"{own.Count} of {minimum} pieces so far");
        var note = FormattableString.Invariant(
            $"{of}: {list}. Your digests have too few picks to fill the book right now, so it comes on that day only if there are {minimum}.");
        return (
            minimum > 3 ? note + " If a piece has waited four weeks, Tokama writes the book from what is here, as long as there are 3." : note,
            $"{of}.");
    }

    /// <summary>The sentence about <see cref="BookContent.LeftOut"/>, on the list and in the e-book.</summary>
    public static string LeftOut(int pieces) =>
        $"{Count(pieces, "piece", "pieces")} didn’t pass Tokama’s checks, so this book was written without {(pieces == 1 ? "it" : "them")}.";

    public const string BooksLead = "The books Tokama wrote for you. Each one is an e-book: download it, or have it emailed to your Kindle.";

    /// <summary>The book's card while it is off.</summary>
    public const string OffCard =
        "Once a week, a short e-book from the pages you saved and the picks you marked Worth it. " + OfferEnd;

    /// <summary>On the Kindle card and on the list.</summary>
    public const string Sending = "Sending. It can take a few minutes to reach your Kindle.";

    public const string OfferEnd = "You download it, or get it on your Kindle.";

    private static DateOnly Day(DateTimeOffset instant, string zone) =>
        DateOnly.FromDateTime(ScheduleMath.ToLocal(zone, instant).DateTime);

    public static string Weekday(DateOnly day) => day.ToString("dddd", CultureInfo.InvariantCulture);
}
