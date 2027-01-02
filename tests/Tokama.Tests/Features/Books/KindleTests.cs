using System.IO.Compression;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using Tokama.Features.Books;
using Tokama.Features.Books.Epub;
using Tokama.Features.Books.Kindle;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Fakes;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Books;

public sealed class KindleTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _to = "name_1@kindle.com";
    private const string _busy = "451 4.3.0 try again later";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Harness : IDisposable
    {
        public Harness(TestDb db)
        {
            TestMail.ConnectAsync(db, Smtp.Port).GetAwaiter().GetResult();
            Host = TestHosts.BuildDigest(db.ConnectionString, null, b =>
            {
                b.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs);
                b.Services.AddSingleton<TimeProvider>(Clock);
            });
        }

        public IHost Host { get; }

        public FakeSmtp Smtp { get; } = new();

        public CapturingLoggerProvider Logs { get; } = new();

        public FakeTimeProvider Clock { get; } = new(BooksSeed.Now);

        public async Task<T> InAsync<TService, T>(Func<TService, Task<T>> work) where TService : notnull
        {
            await using var scope = Host.Services.CreateAsyncScope();
            return await work(scope.ServiceProvider.GetRequiredService<TService>());
        }

        public Task<bool> RunAsync() => InAsync<KindleRunner, bool>(r => r.RunAsync(Ct));

        public Task<KindleAsk> AskAsync(long? book = null) => InAsync<KindleStore, KindleAsk>(s => s.AskAsync(book, Ct));

        public Task<bool> AutoAsync(long book) => InAsync<KindleStore, bool>(async s =>
        {
            await s.AddAutomaticAsync(book, Ct);
            return true;
        });

        public void Dispose()
        {
            Host.Dispose();
            Smtp.Dispose();
        }
    }

    private async Task<BooksSeed> ReaderAsync(string? address = _to)
    {
        // Rows of an earlier test must not be claimed here.
        await using (var c = db.NewContext())
        {
            await c.BookSends.ExecuteDeleteAsync(Ct);
        }

        var reader = await BooksSeed.CreateAsync(db);
        await reader.Reader.SqlAsync(
            $"INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum, next_at, kindle_address) VALUES (1, true, 7, {new TimeOnly(7, 0)}, 5, {BooksSeed.Now.AddDays(6)}, {address})");
        return reader;
    }

    private async Task<long> BookAsync(BooksSeed reader, string title = "A <b>book</b>\r\nBcc: x")
    {
        await using var context = db.NewContext();
        // A reader has one book for each date: every further one is a week older.
        var weeks = await context.Books.CountAsync(Ct);
        var book = new Book
        {
            Status = BookStatus.Ready,
            BookDate = new DateOnly(2026, 12, 20).AddDays(-7 * weeks),
            DueAt = BooksSeed.Now.AddDays(-7 * weeks),
            CreatedAt = BooksSeed.Now,
            ReadyAt = BooksSeed.Now,
            Title = title,
            Cover = BookFiles.Covers[0].Name,
            Content = EpubFileTests.Example(),
            Attempts = 1,
        };
        context.Books.Add(book);
        await context.SaveChangesAsync(Ct);
        context.BookSources.AddRange(Enumerable.Range(1, 4).Select(i => new BookSource { BookId = book.Id, Number = (short)i, SourceId = (book.Id * 1000) + i, Title = $"s{i}" }));
        await context.SaveChangesAsync(Ct);
        return book.Id;
    }

    private async Task<List<BookSend>> RowsAsync(BooksSeed reader)
    {
        await using var context = db.NewContext();
        return await context.BookSends.AsNoTracking().OrderBy(s => s.Id).ToListAsync(Ct);
    }

    [Theory]
    [InlineData("name_123@kindle.com", "name_123@kindle.com")]
    [InlineData("  Name.1+x-Y@KINDLE.com\r\n", "name.1+x-y@kindle.com")]
    [InlineData("a@free.kindle.com", null)]
    [InlineData("a@mail.example", null)]
    [InlineData("a@kindle.com.evil.example", null)]
    [InlineData("a@kindle.com@evil.example", null)]
    [InlineData("a\n@kindle.com", null)]
    [InlineData("a@kindle.com\r\nBcc: b@evil.example", null)]
    [InlineData("A <a@kindle.com>", null)]
    [InlineData("a,b@kindle.com", null)]
    [InlineData("a@\u212Aindle.com", null)]
    [InlineData("\u00E9@kindle.com", null)]
    [InlineData("@kindle.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_a_kindle_address_is_read(string? typed, string? stored) => Assert.Equal(stored, KindleAddress.Read(typed));

    [Fact]
    public async Task Two_presses_of_send_at_once_make_one_email()
    {
        var reader = await ReaderAsync();
        await BookAsync(reader);
        using var h = new Harness(db);
        var held = new HeldStatement(sql => sql.StartsWith("INSERT INTO book_sends", StringComparison.Ordinal));

        async Task<KindleAsk> PressAsync()
        {
            await using var context = db.NewContext(held);
            return await new KindleStore(context, h.Clock).AskAsync(null, Ct);
        }

        held.Armed = true;
        var first = PressAsync();
        await held.ReachedAsync();
        var second = Task.Run(PressAsync, Ct);
        await db.WaitForWritersAsync(1, second);
        held.Release();

        Assert.Equal([KindleAsk.Waiting, KindleAsk.Waiting], await Task.WhenAll(first, second));
        Assert.Single(await RowsAsync(reader));
    }

    [Fact]
    public void The_local_part_has_at_most_64_characters()
    {
        Assert.NotNull(KindleAddress.Read(new string('a', 64) + "@kindle.com"));
        Assert.Null(KindleAddress.Read(new string('a', 65) + "@kindle.com"));
    }

    [Fact]
    public async Task The_automatic_send_is_one_email_with_the_book_and_a_retry_has_the_same_message_id()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        var book = await BookAsync(reader);
        await h.AutoAsync(book);
        await h.AutoAsync(book);
        h.Smtp.Respond = asked => asked == "." ? _busy : null;
        Assert.True(await h.RunAsync());
        Assert.False(await h.RunAsync());
        h.Smtp.Respond = null;
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await h.RunAsync());

        Assert.Equal(2, h.Smtp.Messages.Count);
        var row = Assert.Single(await RowsAsync(reader));
        Assert.All(h.Smtp.Messages, m => Assert.Equal(TestMail.MessageId($"book-send-{row.Id}"), m.MessageId));
        Assert.Equal((BookSendStatus.Sent, null, 1), (row.Status, row.ToAddress, row.Attempts));
        var message = h.Smtp.Messages[0];
        Assert.Equal(TestMail.From, Assert.Single(message.From.Mailboxes).Address);
        Assert.Equal(_to, Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("A <b>book</b> Bcc: x", message.Subject);
        Assert.Null(message.Headers["Bcc"]);
        var file = Assert.IsType<MimePart>(Assert.Single(message.Attachments));
        Assert.Equal("tokama-book-2026-12-20.epub", file.FileName);
        using var content = new MemoryStream();
        await file.Content!.DecodeToAsync(content, Ct);
        using var zip = new ZipArchive(content);
        Assert.Equal("mimetype", zip.Entries[0].FullName);
        Assert.DoesNotContain(h.Logs.Lines, l => l.Contains("kindle.com", StringComparison.Ordinal) || l.Contains(TestMail.From, StringComparison.Ordinal) || l.Contains("Bcc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_row_ends_after_23_hours()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        await h.AutoAsync(await BookAsync(reader));
        h.Smtp.Respond = asked => asked == "." ? _busy : null;
        for (var i = 0; i < 40; i++)
        {
            await h.RunAsync();
            h.Clock.Advance(TimeSpan.FromHours(1));
        }

        var row = Assert.Single(await RowsAsync(reader));
        Assert.Equal((BookSendStatus.Failed, "refused"), (row.Status, row.LastError));
        Assert.InRange(h.Smtp.Messages.Count, 20, 24);

        await reader.Reader.SqlAsync($"UPDATE book_sends SET status = 'pending', to_address = {_to}");
        var before = h.Smtp.Messages.Count;
        Assert.True(await h.RunAsync());
        Assert.Equal((before, "expired"), (h.Smtp.Messages.Count, Assert.Single(await RowsAsync(reader)).LastError));
    }

    [Fact]
    public async Task After_a_crash_the_same_email_goes_out_with_the_same_message_id()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        await h.AutoAsync(await BookAsync(reader));
        await h.RunAsync();

        // The server took it, and the host stopped before it stored that: the row still waits, with the lease of that host.
        await reader.Reader.SqlAsync(
            $"UPDATE book_sends SET status = 'pending', to_address = {_to}, sent_at = NULL, locked_until = {h.Clock.GetUtcNow().AddMinutes(5)}");
        Assert.False(await h.RunAsync());
        h.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True(await h.RunAsync());

        Assert.Equal(2, h.Smtp.Messages.Count);
        Assert.Equal(h.Smtp.Messages[0].MessageId, h.Smtp.Messages[1].MessageId);
        Assert.Equal(BookSendStatus.Sent, Assert.Single(await RowsAsync(reader)).Status);
    }

    [Fact]
    public async Task Two_workers_send_a_row_once()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        await h.AutoAsync(await BookAsync(reader));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => h.RunAsync()));
        Assert.Single(h.Smtp.Messages);
    }

    [Fact]
    public async Task A_second_worker_leaves_a_row_alone_during_a_slow_send()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        await h.AutoAsync(await BookAsync(reader));
        var claimed = true;
        h.Smtp.Respond = asked =>
        {
            if (asked == "." && h.Smtp.Messages.Count == 1)
            {
                h.Clock.Advance(TimeSpan.FromMinutes(14));
                claimed = h.RunAsync().GetAwaiter().GetResult();
            }

            return null;
        };

        await h.RunAsync();

        Assert.False(claimed);
        Assert.Single(h.Smtp.Messages);
    }

    [Theory]
    [InlineData("disconnect", "stopped")]
    [InlineData("stop", "stopped")]
    [InlineData("change", "stopped")]
    [InlineData("off", "stopped")]
    [InlineData("changed while it was claimed", "stopped")]
    [InlineData("delete", "stopped")]
    [InlineData("damaged", "no_book")]
    public async Task Nothing_is_sent_after(string what, string? error)
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        var book = await BookAsync(reader);
        await h.AutoAsync(book);
        await using (var context = db.NewContext())
        {
            var store = new KindleStore(context, h.Clock);
            await (what switch
            {
                "disconnect" => reader.Reader.SqlAsync($"DELETE FROM mail_account"),
                "stop" => store.SetAddressAsync(null, Ct),
                "change" => store.SetAddressAsync("other@kindle.com", Ct),
                "off" => new BookStore(context, new BookPieces(context), h.Clock).TurnOffAsync(Ct),
                "changed while it was claimed" => reader.Reader.SqlAsync($"UPDATE book_settings SET kindle_address = 'other@kindle.com'"),
                "delete" => reader.Reader.SqlAsync($"DELETE FROM books WHERE id = {book}"),
                _ => (Task)reader.Reader.SqlAsync($"UPDATE books SET content = '[]' WHERE id = {book}"),
            });
        }

        if (what is "stop" or "change" or "off")
        {
            // At once, not when the worker comes by: this is how a reader takes the address back.
            Assert.Null(Assert.Single(await RowsAsync(reader)).ToAddress);
        }

        await h.RunAsync();
        Assert.Empty(h.Smtp.Messages);
        var row = Assert.Single(await RowsAsync(reader));
        Assert.Equal(error, row.LastError);
        Assert.Equal(error is null ? BookSendStatus.Pending : BookSendStatus.Failed, row.Status);
        Assert.Equal(error is null ? _to : null, row.ToAddress);
    }

    [Fact]
    public async Task Three_by_hand_in_24_hours_also_at_once_and_after_a_deleted_book()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        long[] books = [await BookAsync(reader), await BookAsync(reader), await BookAsync(reader), await BookAsync(reader), await BookAsync(reader)];
        var asked = await Task.WhenAll(books.Select(b => h.AskAsync(b)));
        Assert.Equal((3, 2), (asked.Count(a => a == KindleAsk.Waiting), asked.Count(a => a == KindleAsk.Limit)));
        await h.RunAsync();
        foreach (var gone in books[..4])
        {
            await reader.Reader.SqlAsync($"DELETE FROM books WHERE id = {gone}");
        }

        Assert.Equal(KindleAsk.Limit, await h.AskAsync());
        Assert.Equal(3, h.Smtp.Messages.Count);
        h.Clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(KindleAsk.Waiting, await h.AskAsync());
        Assert.Equal(KindleAsk.Waiting, await h.AskAsync());
        Assert.Equal(4, (await RowsAsync(reader)).Count);
    }

    // A send that left is stored as sent; one that failed must not bring the stopped row, and its address, back.
    [Theory]
    [InlineData(null, BookSendStatus.Sent)]
    [InlineData(_busy, BookSendStatus.Failed)]
    public async Task Stopping_during_a_send_keeps_the_row_ended(string? answer, BookSendStatus status)
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        await h.AutoAsync(await BookAsync(reader));
        h.Smtp.Respond = asked =>
        {
            if (asked != ".")
            {
                return null;
            }

            using var context = db.NewContext();
            new KindleStore(context, h.Clock).SetAddressAsync(null, Ct).GetAwaiter().GetResult();
            return answer;
        };
        await h.RunAsync();
        var row = Assert.Single(await RowsAsync(reader));
        Assert.Equal((status, null), (row.Status, row.ToAddress));
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_stores_nothing()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync();
        await h.AutoAsync(await BookAsync(reader));
        h.Smtp.Respond = asked =>
        {
            if (asked != ".")
            {
                return null;
            }

            if (h.Smtp.Messages.Count > 1)
            {
                return _busy;
            }

            // The first send takes longer than the lease, and a second worker takes the row meanwhile.
            h.Clock.Advance(TimeSpan.FromMinutes(16));
            Assert.True(h.RunAsync().GetAwaiter().GetResult());
            return null;
        };

        await h.RunAsync();

        var row = Assert.Single(await RowsAsync(reader));
        Assert.Equal((BookSendStatus.Pending, 1, null), (row.Status, row.Attempts, row.SentAt));
    }

    [Fact]
    public async Task No_address_or_no_mail_account_writes_no_row()
    {
        using var h = new Harness(db);
        var reader = await ReaderAsync(null);
        await h.AutoAsync(await BookAsync(reader));
        Assert.Equal(KindleAsk.Nothing, await h.AskAsync());
        await reader.Reader.SqlAsync($"UPDATE book_settings SET kindle_address = {_to}");
        await reader.Reader.SqlAsync($"DELETE FROM mail_account");
        await h.AutoAsync(await BookAsync(reader));
        Assert.Equal(KindleAsk.Nothing, await h.AskAsync());
        Assert.Empty(await RowsAsync(reader));
    }

    [Fact]
    public async Task The_card_and_the_list_through_every_state()
    {
        await TestMail.ConnectAsync(db);
        var reader = await ReaderAsync(null);
        var book = await BookAsync(reader, "One");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        async Task<HttpResponseMessage> PostAsync(string path, string handler, params (string, string)[] fields) =>
            await SignInTestClient.PostFormAsync(client, $"{path}?handler={handler}", await client.GetStringAsync(path, Ct), fields);

        var page = await TodayPage.GetAsync(client, "/settings/schedule");
        Assert.Contains("Two steps, and the first is at Amazon.", page.TextOf("#kindle"), StringComparison.Ordinal);
        Assert.Equal(TestMail.From, page.Document.QuerySelector("#kindle-sender")!.GetAttribute("value"));
        Assert.Contains("Read on a Kindle?", (await TodayPage.GetAsync(client, "/saved/books")).Text, StringComparison.Ordinal);

        using (var refused = await PostAsync("/settings/book", "kindle", ("address", "Ada@Mail.Example")))
        {
            var html = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct));
            Assert.Contains("That isn’t a Kindle address. It ends in @kindle.com, such as name_123@kindle.com.", html, StringComparison.Ordinal);
            Assert.Contains("value=\"Ada@Mail.Example\"", html, StringComparison.Ordinal);
            Assert.Contains("autofocus", html, StringComparison.Ordinal);
        }

        using (var saved = await PostAsync("/settings/book", "kindle", ("address", " Ada_47@kindle.com ")))
        {
            Assert.Contains("Saved. Your next book also goes to your Kindle.", await saved.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Empty(await RowsAsync(reader));
        page = await TodayPage.GetAsync(client, "/settings/schedule");
        Assert.Equal(["ada_47@kindle.com"], page.Texts(".books__kindle-to"));
        page = await TodayPage.GetAsync(client, "/settings/book?kindle=change");
        Assert.Equal("ada_47@kindle.com", page.Document.QuerySelector("#kindle-address")!.GetAttribute("value"));
        Assert.Equal(0, page.Count(".books__kindle-to"));
        Assert.Equal(["Save"], page.Texts("#kindle form .button--primary"));
        Assert.Equal("/settings/book?kindle=open", page.Document.QuerySelector("#kindle form a.button")!.GetAttribute("href"));
        Assert.Contains("A book didn’t arrive?", page.TextOf("#kindle"), StringComparison.Ordinal);

        using (var sent = await PostAsync("/settings/book", "kindleSend"))
        {
            Assert.Contains("Sending. It can take a few minutes to reach your Kindle.", await sent.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Single(await RowsAsync(reader));
        page = await TodayPage.GetAsync(client, "/saved/books");
        Assert.Contains("Being emailed to your Kindle.", page.Texts(".books__meta")[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Send it again", page.Text, StringComparison.Ordinal);
        await reader.Reader.SqlAsync($"UPDATE book_sends SET status = 'sent', sent_at = {new DateTimeOffset(2026, 12, 20, 6, 4, 0, TimeSpan.Zero)}");
        Assert.Contains("Emailed to your Kindle on 20 December at 07:04", (await TodayPage.GetAsync(client, "/saved/books")).Texts(".books__meta")[0], StringComparison.Ordinal);

        // A new send that waits is the newest fact, so it wins over the earlier one that left.
        using (await PostAsync("/settings/book", "kindleSend"))
        {
        }

        var meta = (await TodayPage.GetAsync(client, "/saved/books")).Texts(".books__meta")[0];
        Assert.Contains("Being emailed to your Kindle.", meta, StringComparison.Ordinal);
        Assert.DoesNotContain("Emailed to your Kindle on", meta, StringComparison.Ordinal);
        await reader.Reader.SqlAsync($"DELETE FROM book_sends WHERE status = 'pending'");
        await reader.Reader.SqlAsync($"UPDATE book_sends SET status = 'failed', sent_at = NULL, last_error = 'refused'");
        page = await TodayPage.GetAsync(client, "/saved/books");
        Assert.Equal(["Couldn’t be emailed to your Kindle."], page.Texts(".field__error"));
        Assert.Contains("Send it again", page.Text, StringComparison.Ordinal);
        using (var again = await PostAsync("/saved/books", "send", ("id", $"{book}")))
        {
            Assert.Contains("Sending. It can take", await again.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        page = await TodayPage.GetAsync(client, "/saved/books");
        Assert.DoesNotContain("Send it again", page.Text, StringComparison.Ordinal);
        await reader.Reader.SqlAsync($"UPDATE book_sends SET status = 'failed', last_error = 'refused'");
        using (await PostAsync("/saved/books", "send", ("id", $"{book}")))
        {
        }

        await reader.Reader.SqlAsync($"UPDATE book_sends SET status = 'failed', last_error = 'refused'");
        using (var limit = await PostAsync("/saved/books", "send", ("id", $"{book}")))
        {
            var html = await limit.Content.ReadAsStringAsync(Ct);
            Assert.Contains("You’ve sent 3 books by hand today. Try again tomorrow.", html, StringComparison.Ordinal);
            Assert.Contains("Send it again", html, StringComparison.Ordinal);
        }

        using (var limit = await PostAsync("/settings/book", "kindleSend"))
        {
            Assert.Contains("You’ve sent 3 books by hand today. Try again tomorrow.", await limit.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (await PostAsync("/settings/book", "kindleStop"))
        {
        }

        Assert.Null((await reader.SettingsAsync())!.KindleAddress);
        Assert.Equal(0, (await TodayPage.GetAsync(client, "/saved/books")).Count(".field__error"));

        await reader.Reader.SqlAsync($"DELETE FROM mail_account");
        AssertOnlyTheWayToEmail(await TodayPage.GetAsync(client, "/settings/schedule"));
        Assert.DoesNotContain("Read on a Kindle?", (await TodayPage.GetAsync(client, "/saved/books")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_book_off_the_saved_address_can_be_removed_also_without_a_mail_account()
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE book_settings SET enabled = false, next_at = NULL");
        const string line = "Your Kindle address, name_1@kindle.com, is still saved.";
        foreach (var connected in new[] { true, false })
        {
            await reader.Reader.SqlAsync($"UPDATE book_settings SET kindle_address = {_to}");
            await TestMail.ConnectAsync(db);
            if (!connected)
            {
                await reader.Reader.SqlAsync($"DELETE FROM mail_account");
            }

            await using var factory = new TokamaWebFactory(db.ConnectionString);
            using var client = factory.CreateSignedInClient();
            var page = await TodayPage.GetAsync(client, "/settings/schedule");
            Assert.Contains(line, page.Text, StringComparison.Ordinal);
            Assert.Contains("Remove it", page.Text, StringComparison.Ordinal);

            using var removed = await SignInTestClient.PostFormAsync(client, "/settings/book?handler=kindleStop", page.Html);

            var html = await removed.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("is still saved", html, StringComparison.Ordinal);
            Assert.DoesNotContain("notice", html, StringComparison.Ordinal);
            Assert.Null((await reader.SettingsAsync())!.KindleAddress);
        }
    }

    [Fact]
    public async Task Without_a_mail_account_the_card_leads_to_the_Email_page_and_a_saved_address_can_be_removed()
    {
        var reader = await ReaderAsync();
        await BookAsync(reader, "One");
        await reader.Reader.SqlAsync($"DELETE FROM mail_account");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, "/settings/schedule");
        Assert.Contains(
            "Your Kindle address, name_1@kindle.com, is still saved. Books go to it again when email is set up.",
            page.TextOf("#kindle"), StringComparison.Ordinal);
        Assert.Equal(["Set up email first", "Remove it"], page.Texts("#kindle .button"));

        using var removed = await SignInTestClient.PostFormAsync(client, "/settings/book?handler=kindleStop", page.Html);

        Assert.DoesNotContain("is still saved", await removed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Null((await reader.SettingsAsync())!.KindleAddress);
        AssertOnlyTheWayToEmail(await TodayPage.GetAsync(client, "/settings/schedule"));
    }

    private static void AssertOnlyTheWayToEmail(TodayPage page)
    {
        Assert.Contains("through your own mail account.", page.TextOf("#kindle"), StringComparison.Ordinal);
        Assert.Equal("/settings/notifications#email", page.Document.QuerySelector("#kindle a.button")!.GetAttribute("href"));
        Assert.Equal(["Set up email first"], page.Texts("#kindle .button"));
        Assert.Equal(0, page.Count("#kindle form"));
        Assert.DoesNotContain("kindle.com", page.Text, StringComparison.Ordinal);
    }
}
