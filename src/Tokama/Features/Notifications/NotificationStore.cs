using Microsoft.EntityFrameworkCore;
using Tokama.Features.Notifications.Content;
using Tokama.Shared.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Notifications;

/// <summary>Every query and write of the sender.</summary>
/// <param name="books">Empty while the weekly book is off in this host.</param>
internal sealed class NotificationStore(
    TokamaDbContext db, NotificationSettingsStore settings, IEnumerable<IReadyBooks> books, TimeProvider time)
{
    private static readonly TimeSpan _maxAge = TimeSpan.FromHours(24);

    // At most one email about a refused key in this time, whatever key it was: a reader can have a new key refused as
    // often as they like, and the day's emails are everybody's.
    private static readonly TimeSpan _betweenKeyEmails = TimeSpan.FromHours(24);

    /// <summary>
    /// Writes a row for each email that is due, about a digest or a book of the last 24 hours. Nothing is due without a mail
    /// account, or for what finished before it was connected. A row that exists is left as it is.
    /// The queries read a few of the newest digests through the started_at index, never all of
    /// them: a pass runs every 30 seconds and digests are not pruned.
    /// </summary>
    public async Task AddDueAsync(CancellationToken ct)
    {
        if (await db.MailAccounts.Select(a => (DateTimeOffset?)a.ConnectedAt).SingleOrDefaultAsync(ct) is not { } connectedAt)
        {
            return;
        }

        var now = time.GetUtcNow();
        var since = connectedAt > now - _maxAge ? connectedAt : now - _maxAge;

        await AddReadyAsync(now, since, ct);
        await AddKeyInvalidAsync(now, since, ct);
        await AddDigestFailedAsync(now, since, ct);
        if (books.Any())
        {
            await AddBookReadyAsync(now, since, ct);
        }
    }

    // Each ready book, not only the newest: each one is written once and is another book.
    private Task<int> AddBookReadyAsync(DateTimeOffset now, DateTimeOffset since, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO notifications (user_id, kind, book_id, status, attempts, next_attempt_at, created_at)
            SELECT u.id, 'book_ready', b.id, 'pending', 0, {now}, {now}
            FROM books b
            JOIN users u ON u.id = b.user_id AND u.status = 'active'
            LEFT JOIN notification_settings s ON s.user_id = u.id
            WHERE b.status = 'ready' AND b.ready_at >= {since} AND s.digest_ready IS NOT FALSE
            ON CONFLICT DO NOTHING
            """,
            ct);

    // Only the newest ok digest: all of these emails link to the same page.
    private Task<int> AddReadyAsync(DateTimeOffset now, DateTimeOffset since, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO notifications (user_id, kind, digest_id, status, attempts, next_attempt_at, created_at)
            SELECT u.id, 'digest_ready', d.id, 'pending', 0, {now}, {now}
            FROM users u
            LEFT JOIN notification_settings s ON s.user_id = u.id
            JOIN digests d ON d.id = (
              SELECT x.id FROM digests x WHERE x.status = 'ok'
              ORDER BY x.started_at DESC, x.id DESC LIMIT 1)
            WHERE u.status = 'active' AND d.finished_at >= {since} AND s.digest_ready IS NOT FALSE
              -- A digest that picked nothing sends no email: there is nothing to read.
              AND EXISTS (SELECT 1 FROM picks k WHERE k.digest_id = d.id)
            ON CONFLICT DO NOTHING
            """,
            ct);

    // Read from the key, not from the digest: a key refused in a repair round leaves the digest ok. An email that the
    // limit holds back is written when the time is over, if the key is still refused and the digest is still recent.
    private Task<int> AddKeyInvalidAsync(DateTimeOffset now, DateTimeOffset since, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO notifications (user_id, kind, digest_id, status, attempts, next_attempt_at, created_at)
            SELECT u.id, 'key_invalid', newest.id, 'pending', 0, {now}, {now}
            FROM api_keys a
            CROSS JOIN users u
            JOIN digests newest ON newest.id = (
              SELECT x.id FROM digests x
              WHERE x.finished_at IS NOT NULL
              ORDER BY x.started_at DESC, x.id DESC LIMIT 1)
            WHERE u.status = 'active' AND a.status = 'invalid' AND newest.finished_at >= {since}
              AND NOT EXISTS (
                SELECT 1 FROM notifications n
                WHERE n.user_id = u.id AND n.kind = 'key_invalid'
                  AND ((n.status IN ('pending', 'sent') AND n.created_at >= a.checked_at)
                    OR (n.status = 'sent' AND n.sent_at > {now - _betweenKeyEmails})))
            ON CONFLICT DO NOTHING
            """,
            ct);

    // A skipped run called no model, so it neither counts nor breaks the streak.
    private Task<int> AddDigestFailedAsync(DateTimeOffset now, DateTimeOffset since, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO notifications (user_id, kind, digest_id, status, attempts, next_attempt_at, created_at)
            SELECT u.id, 'digest_failed', newest.id, 'pending', 0, {now}, {now}
            FROM users u
            JOIN digests newest ON newest.id = (
              SELECT x.id FROM digests x
              WHERE x.finished_at IS NOT NULL AND x.status <> 'skipped'
              ORDER BY x.started_at DESC, x.id DESC LIMIT 1)
            WHERE u.status = 'active' AND newest.finished_at >= {since}
              AND (SELECT count(*) FROM (
                     SELECT x.status FROM digests x
                     WHERE x.finished_at IS NOT NULL AND x.status <> 'skipped'
                     ORDER BY x.started_at DESC, x.id DESC LIMIT 3) last_three
                   WHERE last_three.status = 'failed') = 3
              -- That user gets the key email.
              AND COALESCE(newest.error_kind, '') NOT IN ('key_invalid', 'key_unreadable')
              -- One email for each streak: none since the last good digest.
              AND NOT EXISTS (
                SELECT 1 FROM notifications n
                WHERE n.user_id = u.id AND n.kind = 'digest_failed' AND n.status IN ('pending', 'sent')
                  AND NOT EXISTS (
                    SELECT 1 FROM digests d
                    WHERE d.status = 'ok' AND d.finished_at >= n.created_at))
            ON CONFLICT DO NOTHING
            """,
            ct);

    /// <summary>Null for a row that no longer waits: a disconnect may have ended it after the claim.</summary>
    public Task<Notification?> GetAsync(long id, CancellationToken ct) =>
        db.Notifications.AsNoTracking().SingleOrDefaultAsync(n => n.Id == id && n.Status == NotificationStatus.Pending, ct);

    /// <summary>Whether what the email says still holds. Asked again before every attempt.</summary>
    public Task<bool> IsStillTrueAsync(Notification row, CancellationToken ct)
    {
        var (userId, digestId, createdAt) = (row.UserId, row.DigestId, row.CreatedAt);
        var user = db.Users.Where(u => u.Id == userId && u.Status == UserStatus.Active);
        return row.Kind switch
        {
            NotificationKind.DigestReady => user.AnyAsync(
                u => !db.NotificationSettings.Any(s => s.UserId == userId && !s.DigestReady)
                    && db.Digests.Any(d => d.Id == digestId && !db.Digests.Any(n =>
                        n.Status == DigestStatus.Ok
                        && (n.StartedAt > d.StartedAt || (n.StartedAt == d.StartedAt && n.Id > d.Id)))),
                ct),
            NotificationKind.BookReady => user.AnyAsync(
                u => !db.NotificationSettings.Any(s => s.UserId == userId && !s.DigestReady) && db.Books.Any(b => b.Id == row.BookId), ct),
            // A key saved after the row was written is another key: this email is no longer about it.
            NotificationKind.KeyInvalid => user.AnyAsync(
                u => db.ApiKeys.Any(k => k.Status == ApiKeyStatus.Invalid && k.CheckedAt <= createdAt), ct),
            _ => user.AnyAsync(
                u => !db.Digests.Any(digest => digest.Status == DigestStatus.Ok && digest.FinishedAt > createdAt),
                ct),
        };
    }

    /// <summary>Null when the book was deleted or does not open, or while the weekly book is off in this host.</summary>
    public async Task<ReadyBook?> BookAsync(Notification row, CancellationToken ct) =>
        books.FirstOrDefault() is { } source ? await source.FindAsync(row.UserId, row.BookId!.Value, ct) : null;

    public async Task<ReadyDigest> DigestAsync(long userId, long digestId, CancellationToken ct)
    {
        var digest = await db.Digests.AsNoTracking().SingleAsync(d => d.Id == digestId, ct);
        var feeds = await (
            from sent in db.DigestItems
            join item in db.Items on sent.ItemId equals item.Id
            where sent.DigestId == digestId
            select item.FeedId).Distinct().CountAsync(ct);
        var titles = await db.Picks.Where(p => p.DigestId == digestId).OrderBy(p => p.Rank).Select(p => p.Title).ToListAsync(ct);
        var weeklyBook = books.Any() && await settings.BookIsOnAsync(userId, ct);
        return new ReadyDigest(digest.Headline, digest.ItemsInWindow, digest.ItemsConsidered, digest.ItemsDropped, feeds, titles, weeklyBook);
    }

    public Task<ApiKeyInvalidReason?> KeyInvalidReasonAsync(CancellationToken ct) =>
        db.ApiKeys.Select(k => k.InvalidReason).SingleOrDefaultAsync(ct);

    public Task<string?> ErrorKindAsync(long digestId, CancellationToken ct) =>
        db.Digests.Where(d => d.Id == digestId).Select(d => d.ErrorKind).SingleOrDefaultAsync(ct);

    /// <summary>
    /// False, and nothing written, when the lease is lost (another worker may own the row now) or the row was cancelled
    /// meanwhile. An email that left is stored as sent either way.
    /// </summary>
    public async Task<bool> SaveAsync(WorkClaim claim, Notification row, CancellationToken ct)
    {
        var sent = row.Status == NotificationStatus.Sent;
        return await db.Notifications
            .Where(n => n.Id == claim.Id && n.LockedUntil == claim.LeaseUntil && (sent || n.Status == NotificationStatus.Pending))
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(n => n.Status, row.Status)
                    .SetProperty(n => n.Attempts, row.Attempts)
                    .SetProperty(n => n.NextAttemptAt, row.NextAttemptAt)
                    .SetProperty(n => n.SentAt, row.SentAt)
                    .SetProperty(n => n.LastError, row.LastError)
                    .SetProperty(n => n.LockedUntil, (DateTimeOffset?)null),
                ct) > 0;
    }
}
