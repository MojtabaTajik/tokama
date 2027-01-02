using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Fakes;
using Tokama.Tests.Features.Books;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using static Tokama.Tests.Features.Notifications.NotificationHarness;

namespace Tokama.Tests.Features.Notifications;

/// <summary>The "your book is ready" email: who gets it, once, and in which form.</summary>
public sealed class BookEmailTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private static readonly DateTimeOffset _ready = NotificationHarness.Now.AddMinutes(-5);

    private const string _settingsLine = "Email settings: https://tokama.example/settings/notifications#email\n";

    private const string _busy = "451 4.3.0 try again later";

    /// <summary>A reader with the book on, and one ready book of two chapters, 5 and 1 minutes.</summary>
    private async Task<(BooksSeed Reader, long Book)> ReaderAsync(
        string? address = null, DateTimeOffset? readyAt = null, string title = "Warm houses", bool on = true)
    {
        var reader = await BooksSeed.CreateAsync(Db);
        await reader.Reader.SqlAsync(
            $"INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum, next_at, kindle_address) VALUES (1, {on}, 7, {new TimeOnly(7, 0)}, 5, {NotificationHarness.Now.AddDays(6)}, {address})");
        return (reader, await BookAsync(reader, title, readyAt ?? _ready));
    }

    private async Task<long> BookAsync(BooksSeed reader, string title, DateTimeOffset readyAt, BookStatus status = BookStatus.Ready)
    {
        await using var context = Db.NewContext();
        var weeks = await context.Books.CountAsync(Ct);
        var book = new Book
        {
            Status = status,
            BookDate = new DateOnly(2026, 12, 20).AddDays(-7 * weeks),
            DueAt = readyAt,
            CreatedAt = readyAt,
            ReadyAt = readyAt,
            Title = title,
            Content = """{"chapters":[{"title":"secret one","words":1000,"blocks":[],"full":[]},{"title":"secret two","words":10,"blocks":[],"full":[]}]}""",
        };
        context.Books.Add(book);
        await context.SaveChangesAsync(Ct);
        return book.Id;
    }

    private static Task SendRowAsync(BooksSeed reader, long book, string status) => reader.Reader.SqlAsync(
        $"INSERT INTO book_sends (book_id, kind, status, attempts, next_attempt_at, created_at) VALUES ({book}, 'book', {status}, 0, {_ready}, {_ready})");

    [Fact]
    public async Task A_ready_book_sends_one_email_that_offers_the_Kindle_and_holds_nothing_from_the_book_but_its_title()
    {
        var (reader, book) = await ReaderAsync();
        using var harness = NotificationHarness.Create(Db);

        Assert.True(await harness.RunAsync());
        Assert.False(await harness.RunAsync());

        var message = Assert.Single(harness.Sent);
        var row = Assert.Single(await RowsAsync(Db));
        Assert.Equal((NotificationKind.BookReady, (long?)book, null, NotificationStatus.Sent), (row.Kind, row.BookId, row.DigestId, row.Status));
        Assert.Equal(TestMail.MessageId($"tokama-notification-{row.Id}"), message.MessageId);
        Assert.Equal("Your book is ready: Warm houses", message.Subject);
        Assert.Equal(
            "Your book is ready: Warm houses\n\n2 chapters, about 6 minutes.\n\nDownload your book: https://tokama.example/saved/books\n\n"
            + "Read on a Kindle? Tokama can email each new book to it.\nSet it up: https://tokama.example/settings/book?kindle=open\n\n"
            + "You get an email when a digest or your weekly book is ready.\n" + _settingsLine,
            Text(message));
        Assert.Empty(message.Attachments);
        Assert.DoesNotContain("secret", message.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Logs.Lines, l => l.Contains("Warm houses", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("pending", true)]
    [InlineData("sent", true)]
    [InlineData("failed", false)]
    [InlineData(null, false)]
    public async Task With_a_Kindle_address_it_says_so_only_while_the_book_is_on_its_way(string? send, bool says)
    {
        var (reader, book) = await ReaderAsync("a@kindle.com");
        if (send is not null)
        {
            await SendRowAsync(reader, book, send);
        }

        using var harness = NotificationHarness.Create(Db);
        await harness.RunAsync();

        Assert.Equal(
            "Your book is ready: Warm houses\n\n2 chapters, about 6 minutes."
            + (says ? " It’s on its way to your Kindle.\n\nAll your books" : "\n\nDownload your book")
            + ": https://tokama.example/saved/books\n\nYou get an email when a digest or your weekly book is ready.\n"
            + _settingsLine,
            Text(Assert.Single(harness.Sent)));
    }

    [Fact]
    public async Task Without_an_address_no_Kindle_is_offered_when_the_book_is_turned_off()
    {
        await ReaderAsync(on: false);
        using var harness = NotificationHarness.Create(Db);

        await harness.RunAsync();

        Assert.DoesNotContain("Kindle", Text(Assert.Single(harness.Sent)), StringComparison.OrdinalIgnoreCase);
    }

    // A third writer holds the email's key, so both passes find no row and both write it.
    [Fact]
    public async Task Two_passes_at_once_write_and_send_one_book_email()
    {
        var (_, book) = await ReaderAsync();
        using var smtp = new FakeSmtp();
        using var first = NotificationHarness.Create(Db, smtp);
        using var second = NotificationHarness.Create(Db, smtp);

        await NotificationHarness.BehindAsync(
            Db,
            holder => holder.Notifications.Add(new Notification
            {
                Kind = NotificationKind.BookReady,
                BookId = book,
                Status = NotificationStatus.Pending,
                NextAttemptAt = NotificationHarness.Now,
                CreatedAt = NotificationHarness.Now,
            }),
            first.RunAsync,
            second.RunAsync);

        Assert.Equal(NotificationKind.BookReady, Assert.Single(await NotificationHarness.RowsAsync(Db)).Kind);
        Assert.Single(smtp.Messages);
    }

    [Theory]
    [InlineData("emails off")]
    [InlineData("older than a day")]
    [InlineData("still being written")]
    [InlineData("the feature is off")]
    [InlineData("no mail account")]
    public async Task No_book_email_is_due(string why)
    {
        var (reader, book) = await ReaderAsync(readyAt: why == "older than a day" ? NotificationHarness.Now.AddHours(-25) : null);
        switch (why)
        {
            case "emails off":
                await reader.Reader.SqlAsync(
                    $"INSERT INTO notification_settings (id, digest_ready, updated_at) VALUES (1, false, {_ready})");
                break;
            case "still being written":
                await reader.Reader.SqlAsync($"UPDATE books SET status = 'writing' WHERE id = {book}");
                break;
        }

        using var harness = NotificationHarness.Create(Db, settings: new() { ["Books:Enabled"] = why == "the feature is off" ? "false" : "true" });
        if (why == "no mail account")
        {
            await using var context = Db.NewContext();
            await context.MailAccounts.ExecuteDeleteAsync(Ct);
        }

        await harness.RunAsync();

        Assert.Empty(harness.Sent);
        Assert.Empty(await RowsAsync(Db));
    }

    [Theory]
    [InlineData("emails turned off", NotificationStatus.Cancelled)]
    [InlineData("damaged", NotificationStatus.Cancelled)]
    [InlineData("deleted", null)]
    public async Task Nothing_goes_out_at_the_retry_after(string why, NotificationStatus? status)
    {
        var (reader, book) = await ReaderAsync();
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = asked => asked == "." ? _busy : null;
        await harness.RunAsync();
        await (why switch
        {
            "emails turned off" => reader.Reader.SqlAsync($"INSERT INTO notification_settings (id, digest_ready, updated_at) VALUES (1, false, {_ready})"),
            "damaged" => reader.Reader.SqlAsync($"UPDATE books SET content = '[]' WHERE id = {book}"),
            _ => (Task)reader.Reader.SqlAsync($"DELETE FROM books WHERE id = {book}"),
        });

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await harness.RunAsync();

        Assert.Single(harness.Sent);
        Assert.Equal(status, (await RowsAsync(Db)).SingleOrDefault()?.Status);
    }

    [Fact]
    public async Task A_retry_is_the_same_email_also_when_the_book_reached_the_Kindle_in_between()
    {
        var (reader, book) = await ReaderAsync("a@kindle.com");
        await SendRowAsync(reader, book, "pending");
        using var harness = NotificationHarness.Create(Db);
        harness.Smtp.Respond = asked => asked == "." ? _busy : null;
        await harness.RunAsync();
        await reader.Reader.SqlAsync($"UPDATE book_sends SET status = 'sent' WHERE book_id = {book}");
        harness.Smtp.Respond = null;
        harness.Clock.Advance(TimeSpan.FromMinutes(2));

        await harness.RunAsync();

        // A host that stops after the server took the email, before it stored that: the lease ends and the row goes again.
        await reader.Reader.SqlAsync($"UPDATE notifications SET status = 'pending', sent_at = NULL");
        await harness.RunAsync();

        Assert.Equal(3, harness.Sent.Count);
        Assert.Single(harness.Sent.Select(m => (m.MessageId, m.Subject, Text(m))).Distinct());
        Assert.Equal(NotificationStatus.Sent, Assert.Single(await RowsAsync(Db)).Status);
    }

    [Fact]
    public async Task Several_workers_send_each_of_two_books_once()
    {
        var (reader, _) = await ReaderAsync();
        await BookAsync(reader, "An older week", _ready.AddHours(-3));
        using var harness = NotificationHarness.Create(Db);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => harness.RunAsync()));

        Assert.Equal(2, harness.Sent.Count);
        Assert.Equal(2, (await RowsAsync(Db)).Count);
    }

    // A reader without the weekly book gets the digest email word for word as before the book had one.
    [Theory]
    [InlineData("never", "true", false)]
    [InlineData("off", "true", false)]
    [InlineData("on", "true", true)]
    [InlineData("on", "false", false)]
    public async Task The_digest_email_names_the_book_only_for_a_reader_who_has_it(string book, string feature, bool named)
    {
        var reader = await BooksSeed.CreateAsync(Db);
        if (book != "never")
        {
            await reader.Reader.SqlAsync(
                $"INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum, next_at) VALUES (1, {book == "on"}, 7, {new TimeOnly(7, 0)}, 5, {NotificationHarness.Now.AddDays(6)})");
        }

        var digest = await reader.Reader.DigestAsync(considered: 1, started: _ready);
        await reader.Reader.PickAsync(digest, 1, "A title");
        using var harness = NotificationHarness.Create(Db, settings: new() { ["Books:Enabled"] = feature });

        await harness.RunAsync();

        var text = Text(Assert.Single(harness.Sent));
        Assert.EndsWith(
            (named ? "You get an email when a digest or your weekly book is ready." : "You get this email each time a digest is ready.")
            + "\n" + _settingsLine,
            text, StringComparison.Ordinal);
        Assert.Equal(named, text.Contains("book", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("NULL", "NULL")]
    [InlineData("1", "1")]
    public async Task A_row_has_a_digest_or_a_book(string digest, string book)
    {
        var (reader, _) = await ReaderAsync();
        await using var context = Db.NewContext();
#pragma warning disable EF1002 // Fixed words of this test.
        var error = await Assert.ThrowsAnyAsync<DbException>(() => context.Database.ExecuteSqlRawAsync(
            $"INSERT INTO notifications (kind, digest_id, book_id, status, attempts, next_attempt_at, created_at) VALUES ('book_ready', {digest}, {book}, 'pending', 0, {{0}}, {{0}})",
            [_ready], Ct));
#pragma warning restore EF1002
        Assert.Contains("ck_notifications_digest_or_book", error.Message, StringComparison.Ordinal);
    }
}
