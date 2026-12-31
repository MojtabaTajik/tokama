using System.IO.Compression;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tokama.Features.Books;
using Tokama.Features.Books.Epub;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Web;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Books;

/// <summary><c>/saved/books</c> and the download at the page boundary. The clock is Monday 2026-12-21 12:00 UTC.</summary>
public sealed class BooksPageTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _route = "/saved/books";

    private int _books;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => BooksSeed.Now;

    /// <summary>A ready book with the shared example, from one piece for each of its four sources.</summary>
    private async Task<long> BookAsync(
        BooksSeed reader, string title = "A book", BookStatus status = BookStatus.Ready, int saves = 2, BookContent? content = null,
        DateOnly? date = null, long[]? pieces = null)
    {
        var ids = pieces ?? [1, 2, 3, 4];
        await using var context = db.NewContext();
        var book = new Book
        {
            Status = status,
            DueAt = Now,
            BookDate = date ?? new DateOnly(2026, 12, 20).AddDays(7 * _books++),
            CreatedAt = Now,
            ReadyAt = Now,
            Title = title,
            Cover = BookFiles.Covers[0].Name,
            // While it is written, a book holds the chapter titles only.
            Content = content?.ToJson() ?? (status == BookStatus.Writing
                ? new BookContent([new("a", 0, [], []), new("b", 0, [], [])]).ToJson()
                : EpubFileTests.Example()),
            Attempts = 1,
        };
        context.Books.Add(book);
        await context.SaveChangesAsync(Ct);
        if (status == BookStatus.Ready)
        {
            context.BookSources.AddRange(ids.Select((id, i) => new BookSource
            {
                BookId = book.Id,
                Number = (short)(i + 1),
                Kind = i < saves ? BookPieceKind.Save : BookPieceKind.Pick,
                SourceId = id,
                Title = $"source {i + 1}",
            }));
            await context.SaveChangesAsync(Ct);
        }

        return book.Id;
    }

    private static async Task<BooksSeed> TurnedOnAsync(BooksSeed reader)
    {
        await reader.Reader.SqlAsync(
            $"INSERT INTO book_settings (id, enabled, day_of_week, local_time, minimum, next_at) VALUES (1, true, 7, {new TimeOnly(7, 0)}, 5, {Now.AddDays(6)})");
        return reader;
    }

    private static async Task<HttpResponseMessage> DeleteAsync(HttpClient client, string token, long id, long? drawn)
    {
        List<(string, string)> fields = [("id", $"{id}")];
        if (drawn is { } at)
        {
            fields.Add(("drawn", $"{at}"));
        }

        return await SignInTestClient.PostFormAsync(client, _route + "?handler=delete", token, [.. fields]);
    }

    private static List<(string Line, LogLevel Level)> ShelfLines(TokamaWebFactory factory) =>
        [.. factory.Logs.Lines.Zip(factory.Logs.Levels).Where((_, i) => factory.Logs.Categories[i] == typeof(BookShelf).FullName)];

    [Fact]
    public async Task The_list_is_newest_first_and_marks_and_opens_only_the_newest_book()
    {
        var reader = await TurnedOnAsync(await BooksSeed.CreateAsync(db));
        await BookAsync(reader, "Picks only", saves: 0, date: new DateOnly(2025, 12, 28));
        await BookAsync(reader, "Saves only", saves: 4, content: BookContent.Parse(EpubFileTests.Example()) with { LeftOut = 3 }, date: new DateOnly(2026, 12, 13));
        var newest = await BookAsync(reader, "<script>alert(1)</script> & more");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, _route);

        Assert.Equal(["<script>alert(1)</script> & more", "Saves only", "Picks only"], page.Texts(".books__item-title"));
        Assert.Equal(0, page.Count("main script"));
        Assert.Equal(["New Sunday 20 December", "Sunday 13 December", "Sunday 28 December 2025"], page.Texts(".books__item-when"));
        Assert.Equal(
            ["2 chapters 2 min from 2 saves and 2 picks you marked Worth it", "2 chapters 2 min from 4 saves", "2 chapters 2 min from 4 picks you marked Worth it"],
            page.Texts(".books__meta"));
        Assert.Equal(["3 pieces didn’t pass Tokama’s checks, so this book was written without them."], page.Texts(".books__item .page__note"));
        Assert.Equal(1, page.Count("details[open]"));
        Assert.Equal(1, page.Count(".books__item .button--primary"));
        Assert.Equal($"/saved/books/{newest}/epub", page.Document.QuerySelector(".books__item .button--primary")!.GetAttribute("href"));
        Assert.Equal(["1What a heat pump costs in a cold week1 min", "2A loaf that waits in the fridge1 min"], page.Texts("details[open] li"));
        Assert.Equal(["Saved", "Next book", "Books", "Archive"], page.Texts(".tabs__link"));
        Assert.False(page.Response.Headers.Contains("Refresh"));
    }

    [Fact]
    public async Task Twenty_books_are_on_a_page_and_a_wild_page_number_is_no_error()
    {
        var reader = await BooksSeed.CreateAsync(db);
        for (var i = 1; i <= 21; i++)
        {
            await BookAsync(reader, $"Book {i}");
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var first = await TodayPage.GetAsync(client, _route);
        var second = await TodayPage.GetAsync(client, _route + "?page=2");

        Assert.Equal((20, "Book 21"), (first.Count(".books__item"), first.Texts(".books__item-title")[0]));
        Assert.Equal(["Older"], first.Texts("nav[aria-label=Pages] a"));
        Assert.Equal(["Book 1"], second.Texts(".books__item-title"));
        Assert.Equal(["Newer"], second.Texts("nav[aria-label=Pages] a"));
        Assert.Equal(0, second.Count(".chip--ok") + second.Count("details[open]"));
        Assert.Equal(20, (await TodayPage.GetAsync(client, _route + "?page=-5")).Count(".books__item"));
        Assert.Equal(0, (await TodayPage.GetAsync(client, _route + "?page=2147483647")).Count(".books__item"));
    }

    [Fact]
    public async Task A_ready_book_downloads_for_a_signed_in_request_only()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var mine = await BookAsync(reader);
        var (writing, failed) = (await BookAsync(reader, status: BookStatus.Writing), await BookAsync(reader, status: BookStatus.Failed));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });

        using var response = await client.GetAsync($"{_route}/{mine}/epub", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/epub+zip", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("attachment; filename=tokama-book-2026-12-20.epub; filename*=UTF-8''tokama-book-2026-12-20.epub", response.Content.Headers.ContentDisposition!.ToString());
        Assert.True(response.Headers.CacheControl!.NoStore);
        using (var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct))))
        {
            Assert.NotNull(zip.GetEntry("OEBPS/c2.xhtml"));
        }

        foreach (var id in new[] { writing, failed, long.MaxValue })
        {
            using var refused = await client.GetAsync($"{_route}/{id}/epub", Ct);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        using var signedOut = await anonymous.GetAsync($"{_route}/{mine}/epub", Ct);
        Assert.NotEqual(HttpStatusCode.OK, signedOut.StatusCode);
        Assert.Null(signedOut.Content.Headers.ContentDisposition);
    }

    [Fact]
    public async Task Delete_takes_the_book_and_keeps_its_pieces_out_and_a_double_tap_deletes_nothing()
    {
        var reader = await BooksSeed.CreateAsync(db);
        long[] ids = [await reader.SaveAsync("one"), await reader.SaveAsync("two"), await reader.PickAsync("three"), await reader.PickAsync("four")];
        var mine = await BookAsync(reader, pieces: ids);
        var second = await BookAsync(reader, "Second", pieces: [101, 102, 103, 104]);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        var page = await client.GetStringAsync(_route, Ct);
        var drawn = factory.Clock.GetUtcNow().ToUnixTimeMilliseconds();

        using (var tooSoon = await DeleteAsync(client, page, mine, drawn))
        {
            Assert.Equal(HttpStatusCode.NoContent, tooSoon.StatusCode);
        }

        factory.Clock.Advance(PageTime.DoubleTap);
        using (var withoutTime = await DeleteAsync(client, page, mine, null))
        {
            Assert.Equal(_route, withoutTime.RequestMessage!.RequestUri!.AbsolutePath);
        }

        using (var refused = await DeleteAsync(client, page, long.MaxValue, drawn))
        {
            Assert.Equal((HttpStatusCode.OK, _route), (refused.StatusCode, refused.RequestMessage!.RequestUri!.AbsolutePath));
        }

        Assert.Empty(await reader.ExclusionsAsync());
        Assert.Equal(2, (await TodayPage.GetAsync(client, _route)).Count(".books__item"));

        using (var done = await DeleteAsync(client, page, mine, drawn))
        {
            Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        }

        // The same form again: the book is gone, and that is no error.
        using (var again = await DeleteAsync(client, page, mine, drawn))
        {
            Assert.Equal((HttpStatusCode.OK, _route), (again.StatusCode, again.RequestMessage!.RequestUri!.AbsolutePath));
        }

        Assert.Equal(["Second"], (await TodayPage.GetAsync(client, _route)).Texts(".books__item-title"));
        Assert.Equal(4, (await reader.ExclusionsAsync()).Count);
        await using var context = db.NewContext();
        Assert.Empty(await new BookPieces(context).ListAsync(Now, Ct));
        Assert.NotNull(await new BookShelf(context, NullLogger<BookShelf>.Instance).FileAsync(second, Ct));
    }

    [Fact]
    public async Task The_page_checks_again_only_while_a_book_is_being_written()
    {
        var reader = await TurnedOnAsync(await BooksSeed.CreateAsync(db));
        await reader.SaveAsync("one");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var none = await TodayPage.GetAsync(client, _route);
        Assert.Contains(
            "No book yet Your first book can come on Sunday 27 December, about 07:00. It needs 2 pieces of your own by then.",
            none.TextOf(".empty-state"), StringComparison.Ordinal);
        var link = none.Document.QuerySelector(".empty-state a")!;
        Assert.Equal(("/saved/next-book", "button"), (link.GetAttribute("href"), link.ClassName));
        Assert.False(none.Response.Headers.Contains("Refresh"));

        var id = await BookAsync(reader, status: BookStatus.Writing);
        await reader.Reader.SqlAsync($"UPDATE book_settings SET last_book_day = (SELECT book_date FROM books WHERE id = {id})");
        var writing = await TodayPage.GetAsync(client, _route);
        Assert.Contains("Writing your first book 2 chapters from 1 piece.", writing.TextOf(".empty-state"), StringComparison.Ordinal);
        Assert.Equal("15", Assert.Single(writing.Response.Headers.GetValues("Refresh")));
        Assert.Contains("emails you", writing.TextOf(".empty-state"), StringComparison.Ordinal);

        // Behind a link to a book the address has a fragment, so the header names one without it.
        var ready = await BookAsync(reader, date: new DateOnly(2026, 12, 6));
        await reader.Reader.SqlAsync($"UPDATE books SET status = 'ready' WHERE id = {ready}");
        await reader.Reader.SqlAsync($"UPDATE books SET status = 'ready' WHERE id = {id}");
        var newer = await BookAsync(reader, status: BookStatus.Writing, date: new DateOnly(2026, 12, 27));
        var linked = await TodayPage.GetAsync(client, $"{_route}?book={ready}");
        Assert.Equal($"15; url=/saved/books?book={ready}", Assert.Single(linked.Response.Headers.GetValues("Refresh")));
        await reader.Reader.SqlAsync($"DELETE FROM books WHERE id IN ({ready}, {newer})");
        await reader.Reader.SqlAsync($"UPDATE books SET status = 'writing' WHERE id = {id}");

        // With emails off the page promises none.
        await reader.Reader.SqlAsync(
            $"INSERT INTO notification_settings (id, digest_ready, updated_at) VALUES (1, false, {Now})");
        Assert.DoesNotContain("emails you", (await TodayPage.GetAsync(client, _route)).TextOf(".empty-state"), StringComparison.Ordinal);

        // A book that was tried had at least three pieces.
        await reader.SaveAsync("two");
        await reader.SaveAsync("three");
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {BooksSeed.LongText} WHERE save_id IN (SELECT id FROM saves)");
        await reader.Reader.SqlAsync($"UPDATE books SET status = 'failed', problem = 'no_key', content = NULL WHERE id = {id}");
        var failed = await TodayPage.GetAsync(client, _route);
        Assert.Contains("This Sunday’s book didn’t work", failed.TextOf(".notice--warn"), StringComparison.Ordinal);
        Assert.Equal("/settings/api-key", failed.Document.QuerySelector(".notice--warn a")!.GetAttribute("href"));
        Assert.False(failed.Response.Headers.Contains("Refresh"));
        foreach (var page in new[] { none, writing, failed })
        {
            Assert.DoesNotContain("Claude", page.Html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Anthropic", page.Html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_tabs_follow_the_book_being_on_and_there_being_a_book()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await reader.SaveAsync("one");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        using var direct = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        direct.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");

        Assert.Equal(["Saved", "Archive"], (await TodayPage.GetAsync(client, "/saved")).Texts(".tabs__link"));
        using (var none = await direct.GetAsync(_route, Ct))
        {
            Assert.Equal("/settings/schedule#book", none.Headers.Location!.OriginalString);
        }

        await BookAsync(reader);
        Assert.Equal(["Saved", "Books", "Archive"], (await TodayPage.GetAsync(client, "/saved")).Texts(".tabs__link"));
        var off = await TodayPage.GetAsync(client, _route);
        Assert.Equal(["Saved", "Books", "Archive"], off.Texts(".tabs__link"));
        Assert.Equal(0, off.Count(".notice") + off.Count(".empty-state"));

        await TurnedOnAsync(reader);
        Assert.Equal(["Saved", "Next book", "Books", "Archive"], (await TodayPage.GetAsync(client, "/saved/archive")).Texts(".tabs__link"));
        Assert.Equal(["Saved", "Next book", "Books", "Archive"], (await TodayPage.GetAsync(client, "/saved/next-book")).Texts(".tabs__link"));
    }

    [Theory]
    [InlineData("""{"chapters":[{"title":"a","words":1,"full":[]}]}""")]
    [InlineData("""{"chapters":[null]}""")]
    [InlineData("""{"chapters":null}""")]
    [InlineData("""[]""")]
    [InlineData(null)]
    [InlineData("""{"chapters":[{"title":"a","words":1,"blocks":[null],"full":[]}]}""")]
    [InlineData("""{"chapters":[{"title":"a","words":1,"blocks":[{"text":"no sources"}],"full":[]}]}""")]
    [InlineData("""{"chapters":[{"title":"a","words":1,"blocks":[{"quote":"q"}],"full":[]}]}""")]
    [InlineData("""{"chapters":[{"title":"a","words":1,"blocks":[{"text":"t","sources":[9]}],"full":[]}]}""")]
    [InlineData("""{"chapters":[{"title":"a","words":1,"blocks":[{"quote":"q","source":1,"sources":[9]}],"full":[]}]}""")]
    [InlineData("""{"chapters":[{"title":"a","words":1,"blocks":[],"full":[{"source":9,"why":"w"}]}]}""")]
    public async Task A_damaged_book_keeps_its_row_and_Delete_and_closes_nothing(string? content)
    {
        var reader = await BooksSeed.CreateAsync(db);
        await BookAsync(reader, "Whole");
        var damaged = await BookAsync(reader, "Damaged");
        await using (var context = db.NewContext())
        {
            await context.Books.Where(b => b.Id == damaged)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.Content, content), TestContext.Current.CancellationToken);
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, _route);

        var rows = page.Document.QuerySelectorAll(".books__item");
        Assert.Equal(["Damaged", "Whole"], page.Texts(".books__item-title"));
        Assert.Contains("This book can’t be opened.", rows[0].TextContent, StringComparison.Ordinal);
        Assert.Null(rows[0].QuerySelector("a, details, .books__meta"));
        Assert.Equal("button", rows[0].QuerySelector("button[type=submit]")!.ClassName);
        Assert.NotNull(rows[1].QuerySelector("a[download]"));
        using (var download = await client.GetAsync($"{_route}/{damaged}/epub", Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
        }

        var lines = ShelfLines(factory);
        Assert.Equal(2, lines.Count); // the list and the download
        Assert.All(lines, l => Assert.Equal((LogLevel.Warning, true), (l.Level, l.Line.Contains($"Book {damaged} can't be opened", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task A_book_whose_photo_is_not_in_the_list_downloads_without_a_cover_and_says_so_in_the_log()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var id = await BookAsync(reader);
        await reader.Reader.SqlAsync($"UPDATE books SET cover = 'gone.jpg' WHERE id = {id}");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        using var response = await client.GetAsync($"{_route}/{id}/epub", Ct);

        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct)));
        Assert.Null(zip.GetEntry("OEBPS/cover.jpg"));
        Assert.Contains($"Book {id} names a cover photo that is not in the list", Assert.Single(ShelfLines(factory)).Line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Without_a_single_save_the_saved_page_still_leads_to_the_books(bool on, bool feature)
    {
        var reader = await BooksSeed.CreateAsync(db);
        if (on)
        {
            await TurnedOnAsync(reader);
        }
        else
        {
            await BookAsync(reader);
        }

        await using var factory = new TokamaWebFactory(
            db.ConnectionString, new Dictionary<string, string?> { ["Books:Enabled"] = feature ? "true" : "false" });
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, "/saved");

        Assert.Contains("Nothing saved yet", page.Text, StringComparison.Ordinal);
        string[] tabs = !feature ? ["Saved"] : on ? ["Saved", "Next book", "Books"] : ["Saved", "Books"];
        Assert.Equal(tabs, page.Texts(".saves__more-tabs .tabs__link"));
    }

    [Fact]
    public async Task With_the_feature_off_the_page_and_the_download_are_gone()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var id = await BookAsync(reader);
        await using var factory = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["Books:Enabled"] = "false" });
        using var client = factory.CreateSignedInClient();

        foreach (var path in new[] { _route, $"{_route}/{id}/epub" })
        {
            using var response = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    /// <summary>Only a book that is not ready has pieces to read: the page asks a ready one for nothing.</summary>
    [Fact]
    public async Task A_ready_book_without_a_book_time_does_not_stop_the_page()
    {
        var reader = await TurnedOnAsync(await BooksSeed.CreateAsync(db));
        await reader.UsedAsync(BookPieceKind.Save, 1);
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: Now);
        using var client = factory.CreateSignedInClient();

        using var response = await client.GetAsync(_route, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Deleting_the_newer_book_brings_no_old_failure_back()
    {
        var reader = await TurnedOnAsync(await BooksSeed.CreateAsync(db));
        await reader.SaveAsync("one");
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {string.Concat(Enumerable.Repeat("Words. ", 200))} WHERE save_id IN (SELECT id FROM saves)");
        var failed = await BookAsync(reader, status: BookStatus.Failed, date: new DateOnly(2026, 12, 14));
        await reader.Reader.SqlAsync($"UPDATE books SET problem = 'timeout', content = NULL WHERE id = {failed}");
        var newer = await BookAsync(reader, date: new DateOnly(2026, 12, 21));
        await reader.Reader.SqlAsync($"UPDATE book_settings SET last_book_day = {new DateOnly(2026, 12, 21)}");
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: Now);
        using var client = factory.CreateSignedInClient();
        var page = await client.GetStringAsync(_route, Ct);
        var drawn = factory.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        factory.Clock.Advance(PageTime.DoubleTap);
        using (await DeleteAsync(client, page, newer, drawn))
        {
        }

        var after = await TodayPage.GetAsync(client, _route);
        using var asked = await SignInTestClient.PostFormAsync(client, _route + "?handler=write", page);

        Assert.Equal(0, after.Count(".notice--warn"));
        await using var context = db.NewContext();
        Assert.Equal(BookStatus.Failed, (await context.Books.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Empty((await reader.SettingsAsync())!.AskedAt);
    }

    [Fact]
    public async Task Try_again_now_is_there_for_a_failed_book_twice_a_day()
    {
        var reader = await TurnedOnAsync(await BooksSeed.CreateAsync(db));
        foreach (var title in new[] { "one", "two", "three" })
        {
            await reader.SaveAsync(title);
        }

        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {string.Concat(Enumerable.Repeat("Words. ", 200))} WHERE save_id IN (SELECT id FROM saves)");
        await FailedAsync(reader);

        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: Now);
        using var client = factory.CreateSignedInClient();
        var html = await client.GetStringAsync(_route, Ct);
        Assert.Contains("Try again now", html, StringComparison.Ordinal);

        for (var press = 0; press < 2; press++)
        {
            using var response = await SignInTestClient.PostFormAsync(client, _route + "?handler=write", html);
            Assert.Equal((HttpStatusCode.OK, _route), (response.StatusCode, response.RequestMessage!.RequestUri!.AbsolutePath));
        }

        await using var context = db.NewContext();
        Assert.Equal(BookStatus.Writing, (await context.Books.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Single((await reader.SettingsAsync())!.AskedAt);

        await reader.Reader.SqlAsync($"UPDATE books SET status = 'failed'");
        await using (var seed = db.NewContext())
        {
            List<DateTimeOffset> asked = [Now, Now];
            await seed.BookSettings
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.AskedAt, asked), TestContext.Current.CancellationToken);
        }

        var limit = await TodayPage.GetAsync(client, _route);
        Assert.Contains("You’ve tried twice today. You can try again by hand tomorrow.", limit.TextOf(".notice--warn"), StringComparison.Ordinal);
        Assert.DoesNotContain("Try again now", limit.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)] // the reader deleted a save
    [InlineData(true)] // an added pick is "Not interested", and there is no spare one
    public async Task A_failed_book_without_enough_pieces_left_promises_no_try_and_a_press_uses_none(bool filled)
    {
        var reader = await TurnedOnAsync(await BooksSeed.CreateAsync(db));
        var saves = new List<long>();
        for (var i = 0; i < (filled ? 2 : 3); i++)
        {
            saves.Add(await reader.SaveAsync($"own {i}"));
        }

        var pick = filled ? await reader.FillerAsync("added") : 0;
        await reader.Reader.SqlAsync($"UPDATE book_settings SET minimum = 3"); // one pick fills it up
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {BooksSeed.LongText} WHERE save_id IN (SELECT id FROM saves)");
        await FailedAsync(reader);
        await reader.Reader.SqlAsync($"UPDATE book_settings SET retrying = true, next_at = {Now.AddDays(1)}");
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: Now);
        using var client = factory.CreateSignedInClient();
        var before = await client.GetStringAsync(_route, Ct);
        Assert.Contains("Try again now", before, StringComparison.Ordinal);
        Assert.Contains("tries again tomorrow", before, StringComparison.Ordinal);

        if (filled)
        {
            // With the added pick there is enough: the press asks by the same minimum as the run, and is accepted.
            using (await SignInTestClient.PostFormAsync(client, _route + "?handler=write", before))
            {
            }

            await using (var pressed = db.NewContext())
            {
                Assert.Equal(BookStatus.Writing, (await pressed.Books.AsNoTracking().SingleAsync(Ct)).Status);
            }

            await reader.Reader.SqlAsync($"UPDATE books SET status = 'failed'");
            await using (var freed = db.NewContext())
            {
                var row = await freed.BookSettings.SingleAsync(Ct);
                row.AskedAt = [];
                row.NextAt = Now.AddDays(1);
                await freed.SaveChangesAsync(Ct);
            }

            await reader.Reader.StateAsync(pick, PickRating.NotInterested, ratedAt: Now);
        }
        else
        {
            await reader.Reader.SqlAsync($"DELETE FROM saves WHERE id = {saves[0]}");
        }

        var after = await TodayPage.GetAsync(client, _route);
        Assert.Contains(
            "This book no longer has enough pieces to write it. Your 2 pieces", after.TextOf(".notice--warn"), StringComparison.Ordinal);
        Assert.DoesNotContain("tries again", after.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Try again now", after.Html, StringComparison.Ordinal);

        // The form of the page as it was before.
        using var response = await SignInTestClient.PostFormAsync(client, _route + "?handler=write", before);

        await using var context = db.NewContext();
        Assert.Equal(BookStatus.Failed, (await context.Books.AsNoTracking().SingleAsync(Ct)).Status);
        var settings = (await reader.SettingsAsync())!;
        Assert.Empty(settings.AskedAt);
        Assert.Equal(Now.AddDays(1), settings.NextAt);
    }

    private async Task FailedAsync(BooksSeed reader)
    {
        var id = await BookAsync(reader, status: BookStatus.Failed);
        await reader.Reader.SqlAsync($"UPDATE books SET problem = 'timeout', content = NULL WHERE id = {id}");
        await reader.Reader.SqlAsync(
            $"UPDATE book_settings SET last_book_day = (SELECT book_date FROM books WHERE id = {id})");
    }
}
