using Microsoft.EntityFrameworkCore;
using Tokama.Features.Books.Kindle;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Books;

/// <summary>Reads and writes the one <c>book_settings</c> row, and what the reader took out.</summary>
public sealed class BookStore(TokamaDbContext db, BookPieces pieces, TimeProvider time) : INextBook
{
    public const short DefaultDay = 7;
    public const short DefaultMinimum = 5;

    /// <summary><c>books.problem</c> of a book that was being written when the reader turned the weekly book off.</summary>
    public const string Stopped = "stopped";

    /// <summary>What <c>books.problem</c> holds when too few of a failed book's pieces were left for another try.</summary>
    public const string TooFew = "too_few";

    public static readonly TimeOnly DefaultTime = new(7, 0);

    public Task<bool> IsOnAsync(CancellationToken ct) => db.BookSettings.AnyAsync(s => s.Enabled, ct);

    public async Task<IReadOnlySet<long>> PicksThatCanJoinAsync(long[] pickIds, CancellationToken ct) =>
        await IsOnAsync(ct) ? await pieces.PicksThatCanJoinAsync(pickIds, ct) : new HashSet<long>();

    /// <summary>True while the book is off and the reader has not answered the offer.</summary>
    public async Task<bool> CanOfferAsync(CancellationToken ct) =>
        !await db.BookSettings.AnyAsync(s => s.Enabled || s.OfferedAt != null, ct);

    public Task<BookSettings?> GetAsync(CancellationToken ct) => db.BookSettings.AsNoTracking().SingleOrDefaultAsync(ct);

    /// <summary>Whether the reader gets the "book is ready" email. No row means yes, as for Notifications.</summary>
    public async Task<bool> EmailsAsync(CancellationToken ct) =>
        !await db.NotificationSettings.AnyAsync(s => !s.DigestReady, ct);

    /// <summary>The time zone of the schedule, as the digests use it; UTC without one.</summary>
    public async Task<string> ZoneAsync(CancellationToken ct) =>
        await db.Schedules
            .Select(s => s.TimeZone)
            .FirstOrDefaultAsync(ct) ?? "UTC";

    /// <summary>
    /// The next book time, from the reader's present choices and time zone. The pages show this and never <c>next_at</c>, which
    /// can be a failed book's next try.
    /// </summary>
    public DateTimeOffset NextTime(BookSettings settings, string zone) => BookDay.Next(settings, zone, time.GetUtcNow());

    /// <summary>
    /// Moves <c>next_at</c> to the reader's time in the present zone: the zone belongs to the schedule, whose save cannot know
    /// of the book. A due book, a failed book's next try and a book that is being written keep their time. A time that has
    /// passed in the new zone becomes due at once, unless a book or a skip had its week.
    /// </summary>
    public async Task FollowZoneAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (await GetAsync(ct) is not { Enabled: true, Retrying: false, NextAt: { } stored } row || stored <= now)
        {
            return;
        }

        var zone = await ZoneAsync(ct);
        DateTimeOffset? next = BookDay.Slot(row, zone, stored, now) ?? BookDay.Next(row, zone, now);
        if (next != stored)
        {
            // Only over the time that was read: a save or a turn off in between wins.
            await db.BookSettings.Where(s => s.Enabled && !s.Retrying && s.NextAt == stored)
                .ExecuteUpdateAsync(update => update.SetProperty(s => s.NextAt, next), ct);
        }
    }

    /// <summary>Turns the book on with its last choices, or with the defaults. Already on: nothing changes.</summary>
    public async Task TurnOnAsync(CancellationToken ct)
    {
        await AddRowAsync(ct);
        var row = await db.BookSettings.AsNoTracking().SingleAsync(ct);
        DateTimeOffset? next = NextTime(row, await ZoneAsync(ct));
        DateTimeOffset? now = time.GetUtcNow();
        await db.BookSettings.Where(s => !s.Enabled).ExecuteUpdateAsync(
            update => update
                .SetProperty(s => s.Enabled, true)
                .SetProperty(s => s.NextAt, next)
                .SetProperty(s => s.OfferedAt, s => s.OfferedAt ?? now),
            ct);
    }

    /// <summary>"Not now" on the offer.</summary>
    public async Task DeclineAsync(CancellationToken ct)
    {
        await AddRowAsync(ct);
        DateTimeOffset? now = time.GetUtcNow();
        await db.BookSettings.Where(s => s.OfferedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(s => s.OfferedAt, now), ct);
    }

    /// <summary>
    /// Saves the form of a book that is on. A book that is due and a failed book's next try keep their time: a save never
    /// cancels one and never adds one. False when the book is off.
    /// </summary>
    public async Task<bool> SaveAsync(short day, TimeOnly localTime, short minimum, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (await GetAsync(ct) is not { Enabled: true } row)
        {
            return false;
        }

        (row.DayOfWeek, row.LocalTime) = (day, localTime);
        DateTimeOffset? next = NextTime(row, await ZoneAsync(ct));
        return await db.BookSettings.Where(s => s.Enabled).ExecuteUpdateAsync(
            update => update
                .SetProperty(s => s.DayOfWeek, day)
                .SetProperty(s => s.LocalTime, localTime)
                .SetProperty(s => s.Minimum, minimum)
                .SetProperty(s => s.NextAt, s => s.NextAt <= now || s.Retrying ? s.NextAt : next),
            ct) > 0;
    }

    /// <summary>Turns the book off. Its choices, books and pieces stay. True when a book was being written: it was stopped.</summary>
    public async Task<bool> TurnOffAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.BookSettings.Where(s => s.Enabled).ExecuteUpdateAsync(
            update => update
                .SetProperty(s => s.Enabled, false)
                .SetProperty(s => s.NextAt, (DateTimeOffset?)null)
                .SetProperty(s => s.Retrying, false)
                .SetProperty(s => s.LockedUntil, (DateTimeOffset?)null),
            ct);
        await KindleStore.EndWaitingAsync(db, null, ct);

        // The run that has it stops at its next step. Attempts at the limit: turning the book on again does not resume it.
        var stopped = await db.Books.Where(b => b.Status == BookStatus.Writing).ExecuteUpdateAsync(
            update => update
                .SetProperty(b => b.Status, BookStatus.Failed)
                .SetProperty(b => b.Problem, Stopped)
                .SetProperty(b => b.Content, (string?)null)
                .SetProperty(b => b.Attempts, BookDay.MaxAttempts),
            ct);
        await transaction.CommitAsync(ct);
        return stopped > 0;
    }

    /// <summary>False when it is neither one of the reader's pieces now nor one they took out before.</summary>
    public async Task<bool> TakeOutAsync(BookPieceKind kind, long sourceId, CancellationToken ct)
    {
        var mine = await pieces.ListAsync(time.GetUtcNow(), ct);
        if (!mine.Any(p => p.Kind == kind && p.SourceId == sourceId))
        {
            // The same form sent twice: the first one did the work.
            return await db.BookExclusions.AnyAsync(x => x.Kind == kind && x.SourceId == sourceId, ct);
        }

        // Together or not at all: the answer above counts the first row as the whole job.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var name = SnakeCaseEnumConverter.ToSnake(kind.ToString());
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO book_exclusions (kind, source_id) VALUES ({name}, {sourceId}) ON CONFLICT DO NOTHING", ct);
        if (kind == BookPieceKind.Save)
        {
            await ExcludePicksOfSavesAsync([sourceId], ct);
        }
        else
        {
            await ExcludePicksOfTheSameAddressAsync([sourceId], ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Also takes out the picks of the same addresses. <see cref="BookPieces"/> finds a save's address through its
    /// row, so without this the pick would come back when the reader deletes the save.
    /// </summary>
    public async Task ExcludePicksOfSavesAsync(long[] saveIds, CancellationToken ct)
    {
        foreach (var saveId in saveIds)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO book_exclusions (kind, source_id)
                SELECT 'pick', p.id
                FROM saves s
                JOIN items i ON i.canonical_url = s.canonical_url
                JOIN picks p ON p.item_id = i.id
                WHERE s.id = {saveId}
                ON CONFLICT DO NOTHING
                """,
                ct);
        }

        foreach (var page in await BookPieces.PagesOfAsync(db.Saves.Where(s => saveIds.Contains(s.Id)), ct))
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO book_exclusions (kind, source_id)
                SELECT 'pick', p.id
                FROM items i
                JOIN picks p ON p.item_id = i.id
                WHERE i.canonical_url = {page}
                ON CONFLICT DO NOTHING
                """,
                ct);
        }
    }

    /// <summary>
    /// Also takes out the other picks of the same addresses. <see cref="BookPieces"/> lists only the one marked
    /// first, so without this the next one would take its place.
    /// </summary>
    public async Task ExcludePicksOfTheSameAddressAsync(long[] pickIds, CancellationToken ct)
    {
        foreach (var pickId in pickIds)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO book_exclusions (kind, source_id)
                SELECT 'pick', p.id
                FROM picks used
                JOIN items u ON u.id = used.item_id
                JOIN items i ON i.canonical_url = u.canonical_url
                JOIN picks p ON p.item_id = i.id
                WHERE used.id = {pickId}
                ON CONFLICT DO NOTHING
                """,
                ct);
        }
    }

    private Task<int> AddRowAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum)
            VALUES (1, false, {DefaultDay}, {DefaultTime}, {DefaultMinimum})
            ON CONFLICT (id) DO NOTHING
            """,
            ct);
}
