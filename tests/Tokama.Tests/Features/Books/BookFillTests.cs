using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tokama.Features.Books;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Books;

/// <summary>A thin week is filled up with picks: what the writer gets, what is stored and what the pages say.</summary>
public sealed class BookFillTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private const string _outline =
        """{"title":"The whole book","opening":"Two chapters.","chapters":[{"title":"First","pieces":[1,3]},{"title":"Second","pieces":[2,4,5]}]}""";

    /// <summary>The run's clock, Monday 07:00 in Amsterdam: the book is due now.</summary>
    private static DateTimeOffset Due => DigestHarness.Now;

    /// <summary>A reader with this many saves with a text, and then pointers.</summary>
    private async Task<BooksSeed> ReaderAsync(int own, int pointers = 0, short minimum = 5)
    {
        var reader = await BooksSeed.CreateAsync(Db);
        await ApiKeyRows.SeedAsync(Db, "sk-ant-api03-canary-key-000000000000000000");
        for (var i = 1; i <= own + pointers; i++)
        {
            var id = await reader.SaveAsync($"own {i}", Due.AddDays(-3).AddHours(i), $"https://own.example/{i}");
            var text = i <= own ? BooksSeed.LongText : "Too short.";
            await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {text} WHERE save_id = {id}");
        }

        await using var context = Db.NewContext();
        context.BookSettings.Add(new BookSettings
        {
            Enabled = true,
            DayOfWeek = 1,
            LocalTime = new TimeOnly(7, 0),
            Minimum = minimum,
            NextAt = Due,
        });
        await context.SaveChangesAsync(Ct);
        return reader;
    }

    private static StubStep Chapter(params int[] sources) => DigestHarness.Answer(JsonSerializer.Serialize(new
    {
        blocks = sources.Select(n => new { text = "What the piece says, in other words.", sources = new[] { n } }),
        full = Array.Empty<object>(),
    }));

    private static StubStep NoFlags => DigestHarness.Answer("""{"flags":[]}""");

    private static StubStep[] Whole() => [DigestHarness.Answer(_outline), Chapter(1, 3), NoFlags, Chapter(2, 4, 5), NoFlags];

    private static Task<int> RunAsync(DigestHarness harness) =>
        harness.Services.GetServices<IHostedService>().OfType<BookWorker>().Single().RunDueAsync(Ct);

    private async Task<List<string>> OfBookAsync(BooksSeed reader, DateTimeOffset due, int minimum)
    {
        await using var context = Db.NewContext();
        return [.. (await new BookPieces(context).OfBookAsync(new Book { DueAt = due }, minimum, Ct)).Select(p => p.Title)];
    }

    private static List<string> Titles(DigestHarness harness, int request)
    {
        var message = harness.UserMessage(request);
        var start = message.IndexOf("<pieces>\n", StringComparison.Ordinal) + "<pieces>\n".Length;
        using var pieces = JsonDocument.Parse(message[start..message.IndexOf("\n</pieces>", StringComparison.Ordinal)]);
        return [.. pieces.RootElement.EnumerateArray().Select(p => p.GetProperty("title").GetString()!)];
    }

    [Fact]
    public async Task Two_pieces_of_the_reader_are_filled_up_exactly_to_the_minimum_and_the_picks_are_marked()
    {
        var reader = await ReaderAsync(2);
        await reader.FillerAsync("low", PickWeight.Low);
        await reader.FillerAsync("high", PickWeight.High);
        await reader.FillerAsync("exceptional", PickWeight.Exceptional);
        await reader.FillerAsync("medium", PickWeight.Med);
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        Assert.Equal(["own 1", "own 2", "exceptional", "high", "medium"], Titles(harness, 0));
        await using var context = Db.NewContext();
        Assert.Equal(BookStatus.Ready, (await context.Books.SingleAsync(Ct)).Status);
        var sources = await context.BookSources.OrderBy(s => s.Number).ToListAsync(Ct);
        Assert.Equal(["own 1", "own 2"], sources.Where(s => !s.Filled).Select(s => s.Title).Order());
        Assert.Equal(["exceptional", "high", "medium"], sources.Where(s => s.Filled).Select(s => s.Title).Order());
        Assert.All(sources.Where(s => s.Filled), s => Assert.Equal(BookPieceKind.Pick, s.Kind));

        // Nothing tells the model which piece is a filled-in one.
        Assert.DoesNotContain("illed", string.Concat(harness.Handler.Requests.Select(r => r.Body)), StringComparison.Ordinal);
        Assert.DoesNotContain("picked by Tokama", string.Concat(harness.Handler.Requests.Select(r => r.Body)), StringComparison.Ordinal);
    }

    // The book is chosen at its first try, which can be later than the time it was due.
    [Fact]
    public async Task A_save_archived_before_the_book_was_chosen_keeps_its_page_out_of_the_fill_and_a_later_one_does_not()
    {
        const string url = "https://site.example/link";
        var reader = await ReaderAsync(2);
        await reader.FillerAsync("filler", url: url);
        var link = await reader.SaveAsync("link", Due.AddDays(-2), url, text: false);
        var book = new Book { DueAt = Due.AddHours(-3), CreatedAt = Due.AddHours(-1) };
        async Task<List<string>> ChosenAsync(DateTimeOffset archivedAt)
        {
            await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = {archivedAt} WHERE id = {link}");
            await using var context = Db.NewContext();
            return [.. (await new BookPieces(context).OfBookAsync(book, 3, Ct)).Select(p => p.Title)];
        }

        Assert.DoesNotContain("filler", await ChosenAsync(Due.AddHours(-2)));
        Assert.Contains("filler", await ChosenAsync(Due));
    }

    [Theory]
    [InlineData(1, 0, 9, BookSkipReason.Own)]
    [InlineData(0, 2, 9, BookSkipReason.Text)]
    [InlineData(2, 0, 2, BookSkipReason.Picks)] // one pick too few
    public async Task Too_few_of_either_gives_no_book_and_no_request(int own, int pointers, int picks, BookSkipReason why)
    {
        var reader = await ReaderAsync(own, pointers);
        for (var i = 0; i < picks; i++)
        {
            await reader.FillerAsync($"pick {i}");
        }

        using var harness = DigestHarness.Create(Db, []);

        await RunAsync(harness);

        Assert.Empty(harness.Handler.Requests);
        await using var context = Db.NewContext();
        Assert.False(await context.Books.AnyAsync(Ct));
        var settings = (await reader.SettingsAsync())!;
        Assert.Equal((Due, why), (settings.LastSkippedAt!.Value, settings.LastSkippedReason));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task With_enough_pieces_of_their_own_a_reader_gets_the_same_book_with_and_without_picks(int own)
    {
        async Task<(List<string> Requests, string Book)> WriteAsync(bool picks)
        {
            await Db.EmptyAsync("book_sends", "books", "saves", "digests", "subscriptions", "feeds", "schedules", "book_settings", "book_exclusions", "api_keys");

            var reader = await ReaderAsync(own);
            for (var i = 0; picks && i < 6; i++)
            {
                await reader.FillerAsync($"pick {i}", PickWeight.Exceptional);
            }

            using var harness = DigestHarness.Create(Db, Whole());
            await RunAsync(harness);
            await using var context = Db.NewContext();
            var book = await context.Books.SingleAsync(Ct);
            var sources = await context.BookSources.Where(s => s.BookId == book.Id).OrderBy(s => s.Number)
                .Select(s => $"{s.Number} {s.Kind} {s.Title} {s.Url} {s.Site} {s.Filled}").ToListAsync(Ct);
            return ([.. harness.Handler.Requests.Select(r => r.Body)], $"{book.Status} {book.Title} {book.Opening} {book.Content} {string.Join('|', sources)}");
        }

        var without = await WriteAsync(false);
        var with = await WriteAsync(true);

        Assert.Equal(5, without.Requests.Count);
        Assert.Equal(without.Requests, with.Requests);
        Assert.Equal(without.Book, with.Book);
        Assert.DoesNotContain("True", with.Book, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_good_free_picks_of_the_weeks_digests_fill_up_best_first()
    {
        var reader = await ReaderAsync(2);
        await reader.FillerAsync("too old", PickWeight.Exceptional, started: Due.AddDays(-7).AddMinutes(-1));
        await reader.FillerAsync("still running at the book time", PickWeight.Exceptional, started: Due.AddSeconds(-30));
        await reader.FillerAsync("failed digest", PickWeight.Exceptional, status: DigestStatus.Failed);
        await reader.FillerAsync("599 characters", PickWeight.Exceptional, characters: 599);
        await reader.FillerAsync("not interested", PickWeight.Exceptional, url: "https://site.example/no", rating: PickRating.NotInterested);
        await reader.FillerAsync("not interested, picked again", PickWeight.Exceptional, url: "https://site.example/no");
        foreach (var rating in new[] { PickRating.NotInterested, PickRating.WorthIt })
        {
            await reader.FillerAsync("answered, no address", PickWeight.Exceptional, rating: rating, ratedAt: Due.AddDays(-40));
        }

        await reader.Reader.SqlAsync($"UPDATE items SET canonical_url = NULL WHERE title = 'answered, no address'");
        await reader.FillerAsync("a save too", PickWeight.Exceptional, url: "https://own.example/1");
        await reader.ExcludeAsync(BookPieceKind.Pick, await reader.FillerAsync("taken out", PickWeight.Exceptional, url: "https://site.example/out"));
        await reader.FillerAsync("taken out, picked again", PickWeight.Exceptional, url: "https://site.example/out");
        await reader.UsedAsync(BookPieceKind.Pick, await reader.FillerAsync("in a book", PickWeight.Exceptional));

        await reader.FillerAsync("high 2", PickWeight.High, rank: 2);
        await reader.FillerAsync("high 1, older", PickWeight.High, rank: 1, started: Due.AddDays(-2));
        await reader.FillerAsync("high 1, newer", PickWeight.High, rank: 1);
        await reader.FillerAsync("same address, better", PickWeight.Exceptional, rank: 9, url: "https://site.example/same");
        await reader.FillerAsync("same address, worse", PickWeight.High, rank: 1, url: "https://site.example/same");
        await reader.FillerAsync("first second of the week, 600 characters", PickWeight.Low, started: Due.AddDays(-7).AddSeconds(-59), characters: 600);

        Assert.Equal(
            ["own 1", "own 2", "same address, better", "high 1, newer", "high 1, older", "high 2", "first second of the week, 600 characters"],
            await OfBookAsync(reader, Due, 7));
        Assert.Equal(["own 1", "own 2"], await OfBookAsync(reader, Due, 8)); // one is missing, so none is added
    }

    [Fact]
    public async Task An_article_the_reader_marked_is_not_added_once_more_from_another_digest()
    {
        var reader = await ReaderAsync(1);
        await reader.FillerAsync("marked", url: "https://site.example/same", rating: PickRating.WorthIt, ratedAt: Due.AddDays(-1));
        await reader.FillerAsync("the same article", PickWeight.Exceptional, url: "https://site.example/same");
        await reader.FillerAsync("another");

        Assert.Equal(["own 1", "marked", "another"], await OfBookAsync(reader, Due, 3));
    }

    [Fact]
    public async Task A_used_pick_is_in_no_later_book_and_one_that_no_chapter_used_is_free()
    {
        var reader = await ReaderAsync(2);
        var used = await reader.FillerAsync("used", PickWeight.Exceptional);
        await reader.FillerAsync("used too", PickWeight.High);
        await reader.FillerAsync("in no chapter", PickWeight.Med);
        using var harness = DigestHarness.Create(Db, [
            DigestHarness.Answer("""{"title":"T","opening":"O","chapters":[{"title":"A","pieces":[1,2,3,4]}]}"""), Chapter(1, 2, 3, 4), NoFlags]);
        await RunAsync(harness);
        await reader.Reader.StateAsync(used, PickRating.WorthIt, ratedAt: Due.AddHours(1));
        for (var i = 1; i <= 2; i++)
        {
            await reader.SaveAsync($"next {i}", Due.AddHours(i));
        }

        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {BooksSeed.LongText}");

        Assert.Equal(["next 1", "next 2", "in no chapter"], await OfBookAsync(reader, Due.AddDays(1), 3));
        Assert.Equal(["next 1", "next 2"], await OfBookAsync(reader, Due.AddDays(1), 4));
    }

    [Fact]
    public async Task A_retry_is_written_from_the_same_list()
    {
        var reader = await ReaderAsync(2);
        var marked = await reader.FillerAsync("one");
        await reader.FillerAsync("two", rank: 2);
        await reader.FillerAsync("three", rank: 3);
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer("no json"), .. Whole()]);
        await RunAsync(harness);
        await reader.Reader.StateAsync(marked, PickRating.WorthIt, ratedAt: Due.AddHours(2));
        await reader.FillerAsync("a better one, later", PickWeight.Exceptional, started: Due.AddHours(3));
        harness.Clock.SetUtcNow(Due.AddDays(1));

        await RunAsync(harness);

        Assert.Equal(harness.UserMessage(0), harness.UserMessage(1));
        await using var context = Db.NewContext();
        Assert.Equal((BookStatus.Ready, 2), ((await context.Books.SingleAsync(Ct)).Status, (await context.Books.SingleAsync(Ct)).Attempts));
        Assert.Equal(3, await context.BookSources.CountAsync(s => s.Filled, Ct));
    }

    [Theory]
    [InlineData(2, 3)] // two of the reader's own, filled up
    [InlineData(3, 0)] // three by the four-week rule
    public async Task A_retry_whose_pieces_the_reader_took_away_ends_without_a_call(int own, int picks)
    {
        var reader = await ReaderAsync(own);
        await reader.Reader.SqlAsync($"UPDATE saves SET saved_at = {Due.AddDays(-25)} WHERE title = 'own 2'");
        for (var i = 0; i < picks; i++)
        {
            await reader.FillerAsync($"pick {i}");
        }

        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer("no json")]);
        await RunAsync(harness);
        var starts = (await reader.SettingsAsync())!.RunStarts;
        await reader.Reader.SqlAsync($"DELETE FROM saves WHERE title = 'own 1'");
        harness.Clock.SetUtcNow(Due.AddDays(1));

        await RunAsync(harness);

        Assert.Single(harness.Handler.Requests);
        await using var context = Db.NewContext();
        var book = await context.Books.SingleAsync(Ct);
        Assert.Equal((BookStatus.Failed, "too_few", (short)1), (book.Status, book.Problem, book.Attempts));
        var settings = (await reader.SettingsAsync())!;
        Assert.False(settings.Retrying);
        Assert.Equal(starts, settings.RunStarts);

        // Also a press on a page from before starts nothing.
        Assert.False(await new BookRetry(context, new BookPieces(context), harness.Clock).AskAsync(Ct));
    }

    [Theory]
    [InlineData(null)] // one that filled up
    [InlineData(PickRating.WorthIt)]
    public async Task A_page_saved_after_a_pick_brought_it_into_a_book_is_no_piece_again(PickRating? rating)
    {
        var reader = await BooksSeed.CreateAsync(Db);
        var pick = await reader.FillerAsync("used", url: "https://site.example/used", rating: rating, ratedAt: Due.AddDays(-1));
        await reader.UsedAsync(BookPieceKind.Pick, pick);
        await reader.SaveAsync("saved later", Due, "https://site.example/used");
        await reader.SaveAsync("another", Due);

        await using var context = Db.NewContext();
        Assert.Equal(["another"], (await new BookPieces(context).ListAsync(Due, Ct)).Select(p => p.Title));
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: Due.AddHours(1));
        using var client = factory.CreateSignedInClient();
        Assert.Contains("saved later", (await TodayPage.GetAsync(client, "/saved")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_too_few_picks_a_piece_about_to_leave_still_gives_a_book_of_three()
    {
        var reader = await ReaderAsync(3);
        await reader.Reader.SqlAsync($"UPDATE saves SET saved_at = {Due.AddDays(-25)} WHERE title = 'own 1'");
        await reader.FillerAsync("only one");
        using var harness = DigestHarness.Create(Db, [
            DigestHarness.Answer("""{"title":"T","opening":"O","chapters":[{"title":"A","pieces":[1,2,3]}]}"""), Chapter(1, 2, 3), NoFlags]);

        await RunAsync(harness);

        Assert.Equal(["own 1", "own 2", "own 3"], Titles(harness, 0));
        await using var context = Db.NewContext();
        Assert.False(await context.BookSources.AnyAsync(s => s.Filled, Ct));
    }

    private const string _start = "save a page or mark a pick Worth it. Tokama adds the best picks from your digests for the rest.";
    private const string _time = "Monday 28 December, about 07:00";
    private const string _four = " If a piece has waited four weeks, Tokama writes the book from what is here, as long as there are 3.";

    [Theory]
    [InlineData(5, 5, 0, 9, "5 pieces so far: 5 saves.", "5 pieces so far.")]
    [InlineData(5, 3, 0, 9, "3 pieces so far: 3 saves. Tokama adds its 2 best picks from your digests, marked “picked by Tokama”.",
        "3 pieces so far, and Tokama adds 2 picks.")]
    [InlineData(5, 4, 0, 1, "4 pieces so far: 4 saves. Tokama adds its best pick from your digests, marked “picked by Tokama”.",
        "4 pieces so far, and Tokama adds 1 pick.")]
    [InlineData(5, 3, 0, 1,
        "3 of 5 pieces so far: 3 saves. Your digests have too few picks to fill the book right now, so it comes on that day only if there are 5." + _four,
        "3 of 5 pieces so far.")]
    [InlineData(3, 2, 0, 0,
        "2 of 3 pieces so far: 2 saves. Your digests have too few picks to fill the book right now, so it comes on that day only if there are 3.",
        "2 of 3 pieces so far.")]
    [InlineData(5, 0, 2, 9,
        "2 pieces so far: 2 saves. None of them has enough text to write from, so a book needs one more piece that has: save a page or mark a pick Worth it.",
        "2 pieces so far, none with enough text for a book.")]
    [InlineData(5, 1, 0, 9, "1 piece so far: 1 save. A book needs 2 of your own by then: " + _start, "1 piece so far. A book needs 2 of your own.")]
    [InlineData(5, 0, 0, 9, "No pieces yet. A book needs 2 of your own by then: " + _start, "No pieces yet. A book needs 2 of your own.")]
    public async Task Next_book_and_the_settings_keep_the_date_and_say_what_will_happen(
        short minimum, int own, int pointers, int picks, string note, string card)
    {
        var reader = await ReaderAsync(own, pointers, minimum);
        for (var i = 0; i < picks; i++)
        {
            await reader.FillerAsync($"pick {i}");
        }

        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: Due.AddHours(1));
        using var client = factory.CreateSignedInClient();

        var next = await TodayPage.GetAsync(client, "/saved/next-book");
        Assert.Equal((_time, note), (next.TextOf(".books__next-when"), next.TextOf(".books__next .page__note")));
        Assert.Equal(own + pointers, next.Count(".row")); // the picks are not listed
        var settings = await TodayPage.GetAsync(client, "/settings/schedule");
        Assert.Equal(card + " See what is in it", settings.Texts("#book .page__note")[0]);
    }

    [Fact]
    public async Task A_listed_piece_that_leaves_before_the_day_is_not_none_yet()
    {
        var reader = await ReaderAsync(1);
        await reader.Reader.SqlAsync($"UPDATE saves SET saved_at = {Due.AddDays(-25)}");
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: Due.AddHours(1));
        using var client = factory.CreateSignedInClient();

        var next = await TodayPage.GetAsync(client, "/saved/next-book");
        var settings = await TodayPage.GetAsync(client, "/settings/schedule");

        Assert.Equal(1, next.Count(".row"));
        Assert.Equal("No piece stays until that day. A book needs 2 of your own by then: " + _start, next.TextOf(".books__next .page__note"));
        Assert.StartsWith("No pieces yet. A book needs 2 of your own.", settings.Texts("#book .page__note")[0], StringComparison.Ordinal);
    }

    private const string _nothing = " Nothing was written and nothing was charged.";
    private const string _needs = "A book needs 2 pieces of your own, saves or picks you marked Worth it, and there were fewer.";

    [Theory]
    [InlineData(0, 0, _needs + _nothing, new string[0])]
    [InlineData(1, 0, _needs + " Your 1 piece waits for next Monday." + _nothing, new[] { "See the 1 piece" })]
    [InlineData(0, 3, "None of your pieces had enough text to write a book from. Your 3 pieces wait for next Monday." + _nothing,
        new[] { "See the 3 pieces" })]
    [InlineData(3, 0,
        "You had fewer pieces than your book needs, and your digests had too few picks to fill it up. Your 3 pieces wait for next Monday." + _nothing,
        new[] { "See the 3 pieces", "Change the minimum" })]
    public async Task The_notice_of_a_week_without_a_book_says_why(int own, int pointers, string text, string[] buttons)
    {
        var reader = await ReaderAsync(own, pointers);
        using (var harness = DigestHarness.Create(Db, []))
        {
            await RunAsync(harness);
        }

        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: Due.AddHours(1));
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, "/saved/books");

        Assert.Contains("No book this Monday", page.TextOf(".notice"), StringComparison.Ordinal);
        Assert.Contains(text, page.TextOf(".notice"), StringComparison.Ordinal);
        Assert.Equal(buttons, page.Texts(".notice .button"));
    }

    [Fact]
    public async Task The_notice_stays_and_keeps_its_reason_when_the_next_book_can_be_filled()
    {
        var reader = await ReaderAsync(1);
        using (var harness = DigestHarness.Create(Db, []))
        {
            await RunAsync(harness);
        }

        var id = await reader.SaveAsync("second", Due.AddMinutes(10));
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {BooksSeed.LongText} WHERE save_id = {id}");
        for (var i = 0; i < 3; i++)
        {
            await reader.FillerAsync($"pick {i}");
        }

        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: Due.AddHours(1));
        using var client = factory.CreateSignedInClient();

        var notice = (await TodayPage.GetAsync(client, "/saved/books")).TextOf(".notice");

        Assert.Contains(_needs + " Your 2 pieces are in next Monday’s book." + _nothing, notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_label_outlives_the_pick_and_its_digest()
    {
        var reader = await ReaderAsync(2);
        for (var i = 1; i <= 3; i++)
        {
            await reader.FillerAsync($"pick {i}", rank: i);
        }

        using (var harness = DigestHarness.Create(Db, Whole()))
        {
            await RunAsync(harness);
        }

        await reader.Reader.SqlAsync($"DELETE FROM digests");
        await using var factory = new TokamaWebFactory(Db.ConnectionString, clockStart: Due.AddHours(1));
        using var client = factory.CreateSignedInClient();

        var page = await TodayPage.GetAsync(client, "/saved/books");

        Assert.Contains("from 2 saves, and 3 picked by Tokama", page.TextOf(".books__meta"), StringComparison.Ordinal);
        using var file = await client.GetAsync(page.Document.QuerySelector("a[download]")!.GetAttribute("href"), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var pages = EpubFileTests.Pages(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(3, string.Concat(pages.Values).Split(" · picked by Tokama").Length - 1);
        Assert.Contains("Tokama added 3 of the best picks", pages["OEBPS/end.xhtml"], StringComparison.Ordinal);
    }
}
