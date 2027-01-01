using Microsoft.EntityFrameworkCore;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Books;

/// <summary>A save or a pick that no book has used: the reader's own, or a pick that fills up a thin week.</summary>
/// <param name="ChosenAt">When it was saved or marked Worth it. Of a pick that fills up: when its digest finished.</param>
/// <param name="Medium">What a save is of. A pick is a page.</param>
/// <param name="Characters">Of its stored text, in code points.</param>
/// <param name="Filled">Tokama added it; the reader did not choose it.</param>
public sealed record BookPiece(
    BookPieceKind Kind, long SourceId, string Title, string? Url, string Site, SaveKind Medium, int Minutes, int Characters,
    DateTimeOffset ChosenAt, bool Filled = false)
{
    /// <summary>Saved text is deleted after 30 days, so a piece leaves before that.</summary>
    public static readonly TimeSpan Waits = TimeSpan.FromDays(28);

    public const int WritableCharacters = 600;

    /// <summary>Under 600 characters a piece is only pointed at: no paragraph and no quote is asked from it.</summary>
    public bool IsPointer => Characters < WritableCharacters;

    public DateTimeOffset LeavesAt => ChosenAt + Waits;
}

/// <summary>What the pages say about the next book.</summary>
/// <param name="All">The reader's own pieces, also those that leave before the book time.</param>
/// <param name="Counted">Those that are still there at the book time.</param>
/// <param name="Picks">How many picks could fill up a book, counted up to the minimum.</param>
public sealed record NextBookPieces(IReadOnlyList<BookPiece> All, IReadOnlyList<BookPiece> Counted, int Picks)
{
    /// <summary>How many picks Tokama would add. 0 when none are needed, when there are too few, or when the reader has too few pieces of their own.</summary>
    public int Fill(int minimum)
    {
        var missing = minimum - Counted.Count;
        return missing > 0 && missing <= Picks && BookDay.CanFill(Counted) ? missing : 0;
    }

    /// <summary>Whether a book would come of this.</summary>
    public bool Expects(int minimum) => BookDay.CanFill(Counted) && (Counted.Count >= minimum || Fill(minimum) > 0);
}

/// <summary>What the next book is written from. The one place that knows the rule: the pages, the offer and the writer ask it.</summary>
public sealed class BookPieces(TokamaDbContext db)
{
    /// <summary>A thin week is filled up from the digests of this long before the book time.</summary>
    private static readonly TimeSpan _fillsFrom = TimeSpan.FromDays(7);

    /// <summary>The pieces that have not left at <paramref name="at"/>, oldest first.</summary>
    public Task<List<BookPiece>> ListAsync(DateTimeOffset at, CancellationToken ct) => ListAsync(at, chosen: at, ct);

    /// <param name="chosen">When the pieces are taken. A save archived after this moment was already chosen, and stays.</param>
    private async Task<List<BookPiece>> ListAsync(DateTimeOffset at, DateTimeOffset chosen, CancellationToken ct)
    {
        var saves = await Saves(at, chosen).ToListAsync(ct);
        var picks = await Picks(at, chosen, await PagesOfAsync(KeepsOut(at, chosen), ct)).ToListAsync(ct);
        return
        [
            .. saves
                .Select(s => new BookPiece(
                    BookPieceKind.Save, s.Id, s.Title, s.Url, WebAddress.TryParse(s.Url, out var url) ? url.Host : "",
                    s.Kind, s.Minutes, s.Characters, s.SavedAt))
                .Concat(picks
                    .DistinctBy(p => p.CanonicalUrl ?? FormattableString.Invariant($"pick {p.Id}"), StringComparer.Ordinal)
                    .Select(p => Piece(p, p.RatedAt)))
                .OrderBy(p => p.ChosenAt).ThenBy(p => p.Kind).ThenBy(p => p.SourceId),
        ];
    }

    /// <summary>
    /// The pieces of this book's day, for each of its tries: of those chosen by then, the ones that still have a text and are
    /// free. A thin week is filled up with picks, which stand after the reader's own. A save archived before the book's
    /// first try is not in it; one archived later stays, because a book already being made keeps its pieces.
    /// </summary>
    public async Task<List<BookPiece>> OfBookAsync(Book book, int minimum, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(book);
        var own = BookDay.Choose(await ListAsync(book.DueAt, book.CreatedAt, ct), book.DueAt);
        return [.. own, .. await FillAsync(own, minimum, book.DueAt, book.CreatedAt, ct)];
    }

    /// <summary>For the pages: the next book as it would be with the digests of the last days, up to now.</summary>
    public async Task<NextBookPieces> NextAsync(int minimum, DateTimeOffset next, DateTimeOffset now, CancellationToken ct)
    {
        var all = await ListAsync(now, ct);
        List<BookPiece> counted = [.. all.Where(p => p.LeavesAt >= next)];
        return new(all, counted, (await BestAsync(minimum, now, chosen: now, ct)).Count);
    }

    /// <summary>The best picks that bring the reader's own pieces up to the minimum: exactly that many, or none.</summary>
    private async Task<List<BookPiece>> FillAsync(
        List<BookPiece> own, int minimum, DateTimeOffset at, DateTimeOffset chosen, CancellationToken ct)
    {
        var missing = minimum - own.Count;
        if (missing <= 0 || !BookDay.CanFill(own))
        {
            return [];
        }

        var best = await BestAsync(missing, at, chosen, ct);
        if (best.Count < missing)
        {
            return [];
        }

        var ids = best.Select(p => p.Id).ToList();
        var rows = await (
            from p in db.Picks
            join i in db.Items on p.ItemId equals i.Id
            where ids.Contains(p.Id)
            select new PickRow(p.Id, p.Title, p.Url, p.SourceTitle, i.CanonicalUrl, i.Text, default)).ToDictionaryAsync(p => p.Id, ct);

        // One can be deleted between the two queries.
        return rows.Count < missing ? [] : [.. best.Select(p => Piece(rows[p.Id], p.FinishedAt) with { Filled = true })];
    }

    /// <summary>The best picks that can fill up a book of this time, one for each address.</summary>
    private async Task<List<(long Id, DateTimeOffset FinishedAt)>> BestAsync(
        int count, DateTimeOffset at, DateTimeOffset chosen, CancellationToken ct)
    {
        // A pick the reader marked after this moment was not their own yet, so a later try finds it again.
        var since = at - _fillsFrom;
        var answered =
            from r in db.PickStates
            join p in db.Picks on r.PickId equals p.Id
            join i in db.Items on p.ItemId equals i.Id
            where i.CanonicalUrl != null
                && (r.Rating == PickRating.NotInterested || (r.Rating == PickRating.WorthIt && r.RatedAt <= at))
            select i.CanonicalUrl;

        var episodePages = await PagesOfAsync(KeepsOut(at, chosen), ct);

        // By the end of the digest: one that was still running at the book time is in no try, so a retry cannot gain picks.
        var found = await (
            from f in FreePicks(at, chosen, episodePages)
            join d in db.Digests on f.Pick.DigestId equals d.Id
            where d.Status == DigestStatus.Ok && d.FinishedAt > since && d.FinishedAt <= at
                && f.Item.Text.Length >= BookPiece.WritableCharacters
                && !db.PickStates.Any(r => r.PickId == f.Pick.Id
                    && (r.Rating == PickRating.NotInterested || (r.Rating == PickRating.WorthIt && r.RatedAt <= at)))
                && (f.Item.CanonicalUrl == null || !answered.Contains(f.Item.CanonicalUrl))
            select new { f.Pick.Id, f.Pick.Weight, f.Pick.Rank, d.FinishedAt, f.Item.CanonicalUrl }).ToListAsync(ct);
        return
        [
            .. found
                .OrderBy(p => Order(p.Weight)).ThenBy(p => p.Rank).ThenByDescending(p => p.FinishedAt).ThenBy(p => p.Id)
                .DistinctBy(p => p.CanonicalUrl ?? FormattableString.Invariant($"pick {p.Id}"), StringComparer.Ordinal)
                .Take(count)
                .Select(p => (p.Id, p.FinishedAt!.Value)),
        ];
    }

    private static int Order(PickWeight weight) => weight switch
    {
        PickWeight.Exceptional => 0,
        PickWeight.High => 1,
        PickWeight.Med => 2,
        _ => 3,
    };

    private static BookPiece Piece(PickRow p, DateTimeOffset chosenAt) => new(
        BookPieceKind.Pick, p.Id, p.Title, p.Url, p.Site, SaveKind.Page, ReadingTime.Minutes(p.Text), PlainText.Length(p.Text), chosenAt);

    private IQueryable<SaveRow> Saves(DateTimeOffset at, DateTimeOffset chosen)
    {
        var since = at - BookPiece.Waits;
        var gone = Gone(BookPieceKind.Save);

        // An article a pick brought into a book is used, also when the reader saves its page afterwards.
        var goneAddresses = GoneAddresses();
        return
            from s in db.Saves
            join t in db.SaveTexts on s.Id equals t.SaveId
            where s.SavedAt >= since && (s.ArchivedAt == null || s.ArchivedAt > chosen)
                && !gone.Contains(s.Id) && !goneAddresses.Contains(s.CanonicalUrl)
            select new SaveRow(s.Id, s.Title, s.Url, s.Kind, s.ReadMinutes, t.Text.Length, s.SavedAt);
    }

    private IQueryable<PickRow> Picks(DateTimeOffset at, DateTimeOffset chosen, string[] episodePages)
    {
        var since = at - BookPiece.Waits;
        return
            from f in FreePicks(at, chosen, episodePages)
            join r in db.PickStates on f.Pick.Id equals r.PickId
            where r.Rating == PickRating.WorthIt && r.RatedAt >= since
            orderby r.RatedAt, f.Pick.Id
            select new PickRow(f.Pick.Id, f.Pick.Title, f.Pick.Url, f.Pick.SourceTitle, f.Item.CanonicalUrl, f.Item.Text, r.RatedAt!.Value);
    }

    /// <summary>The picks with a stored article that no book used, that were not taken out, and that are not a save too.</summary>
    private IQueryable<FreePick> FreePicks(DateTimeOffset at, DateTimeOffset chosen, string[] episodePages)
    {
        var gone = Gone(BookPieceKind.Pick);
        var saved = KeepsOut(at, chosen).Select(s => s.CanonicalUrl);
        var goneAddresses = GoneAddresses();
        return
            from p in db.Picks
            join i in db.Items on p.ItemId equals i.Id
            where !gone.Contains(p.Id)
                && (i.CanonicalUrl == null
                    || (!saved.Contains(i.CanonicalUrl) && !episodePages.Contains(i.CanonicalUrl) && !goneAddresses.Contains(i.CanonicalUrl)))
            select new FreePick { Pick = p, Item = i };
    }

    /// <summary>
    /// The saves whose page no pick may bring in. The save wins: an address that is a piece as a save, or was one, is not
    /// a piece again as a pick. An archived save keeps its page out, however old it is and also as a link without a text.
    /// </summary>
    private IQueryable<Save> KeepsOut(DateTimeOffset at, DateTimeOffset chosen)
    {
        var since = at - BookPiece.Waits;
        var goneSaves = Gone(BookPieceKind.Save);
        return db.Saves.Where(s => goneSaves.Contains(s.Id) || s.ArchivedAt <= chosen
            || (s.SavedAt >= since && db.SaveTexts.Any(t => t.SaveId == s.Id)));
    }

    /// <summary>The pages of the episodes among these saves, in the form of <c>items.canonical_url</c>.</summary>
    // An episode is stored under its sound's address, so that a page can hold several; it stands for its page too.
    internal static async Task<string[]> PagesOfAsync(IQueryable<Save> saves, CancellationToken ct) =>
    [
        .. (await saves.Where(s => s.Kind == SaveKind.Episode).Select(s => s.Url).ToListAsync(ct))
            .Select(url => ItemUrl.Canonical(new Uri(url))!),
    ];

    /// <summary>
    /// Of these picks, those that "Worth it" would put in the next book: the article is stored, neither
    /// the pick nor its address was used or taken out, and the address is not an archived save.
    /// </summary>
    public async Task<IReadOnlySet<long>> PicksThatCanJoinAsync(long[] pickIds, CancellationToken ct)
    {
        var gone = Gone(BookPieceKind.Pick);
        var goneSaves = Gone(BookPieceKind.Save);
        var closedSaves = db.Saves.Where(s => goneSaves.Contains(s.Id) || s.ArchivedAt != null);
        var closedSaveAddresses = closedSaves.Select(s => s.CanonicalUrl);
        var episodePages = await PagesOfAsync(closedSaves, ct);
        var goneAddresses = GoneAddresses();
        var ids = await (
            from p in db.Picks
            join i in db.Items on p.ItemId equals i.Id
            where pickIds.Contains(p.Id) && !gone.Contains(p.Id)
                && (i.CanonicalUrl == null
                    || (!closedSaveAddresses.Contains(i.CanonicalUrl) && !episodePages.Contains(i.CanonicalUrl)
                        && !goneAddresses.Contains(i.CanonicalUrl)))
            select p.Id).ToListAsync(ct);
        return ids.ToHashSet();
    }

    /// <summary>
    /// A later digest can pick a used or taken-out address again, as a new pick with an id of its own. The address is
    /// read from the earlier pick's article, so it is known as long as that article is stored.
    /// </summary>
    private IQueryable<string> GoneAddresses()
    {
        var gone = Gone(BookPieceKind.Pick);
        return from g in db.Picks
               join a in db.Items on g.ItemId equals a.Id
               where gone.Contains(g.Id) && a.CanonicalUrl != null
               select a.CanonicalUrl!;
    }

    /// <summary>The ids of one kind that a book used, that the reader took out, or that a deleted book had used.</summary>
    private IQueryable<long> Gone(BookPieceKind kind) =>
        db.BookSources
            .Where(s => s.Kind == kind)
            .Select(s => s.SourceId)
            .Concat(db.BookExclusions.Where(x => x.Kind == kind).Select(x => x.SourceId));

    private sealed class FreePick
    {
        public required Pick Pick { get; init; }

        public required Item Item { get; init; }
    }

    internal sealed record SaveRow(long Id, string Title, string Url, SaveKind Kind, short Minutes, int Characters, DateTimeOffset SavedAt);

    internal sealed record PickRow(long Id, string Title, string? Url, string Site, string? CanonicalUrl, string Text, DateTimeOffset RatedAt);
}
