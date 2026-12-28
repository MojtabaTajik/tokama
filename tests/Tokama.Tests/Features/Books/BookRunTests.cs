using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Books;
using Tokama.Features.Books.Epub;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Books;

/// <summary>The writer in the real digest host. The provider's HTTP answers come from a stub; nothing is ever sent.</summary>
public sealed class BookRunTests(PostgresFixture postgres) : DigestTestBase(postgres)
{
    private const string _key = "sk-ant-api03-canary-key-000000000000000000";
    private const string _outline =
        """{"title":"The whole book","opening":"Two chapters this week.","chapters":[{"title":"First","pieces":[1,2]},{"title":"Second","pieces":[3]}]}""";

    private static DateTimeOffset Now => DigestHarness.Now;

    /// <summary>A reader whose book is due now, Monday 07:00 in Amsterdam, with two saves and a pick.</summary>
    private async Task<BooksSeed> ReaderAsync(string? pickUrl = "https://site.example/pick")
    {
        var reader = await BooksSeed.CreateAsync(Db);
        await ApiKeyRows.SeedAsync(Db, _key);
        await SaveAsync(reader, "canary one", -3);
        await SaveAsync(reader, "canary two", -2);
        await PickAsync(reader, "canary three", pickUrl);
        await using var context = Db.NewContext();
        context.BookSettings.Add(new BookSettings
        {
            UserId = reader.UserId,
            Enabled = true,
            DayOfWeek = 1,
            LocalTime = new TimeOnly(7, 0),
            Minimum = 3,
            NextAt = Now,
        });
        await context.SaveChangesAsync(Ct);
        return reader;
    }

    private static string Text(string title) =>
        $"The plain words of {title} are here. " + string.Concat(Enumerable.Repeat("More of the text follows. ", 40));

    private static async Task SaveAsync(BooksSeed reader, string title, int days)
    {
        var id = await reader.SaveAsync(title, Now.AddDays(days));
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {Text(title)} WHERE save_id = {id}");
    }

    private static async Task PickAsync(BooksSeed reader, string title, string? url)
    {
        var id = await reader.PickAsync(title, Now.AddDays(-1), url);
        await reader.Reader.SqlAsync($"UPDATE items SET text = {Text(title)} WHERE id = (SELECT item_id FROM picks WHERE id = {id})");
    }

    private static StubStep Chapter(params int[] sources) => DigestHarness.Answer(JsonSerializer.Serialize(new
    {
        blocks = sources.Select(n => new { text = "What the piece says, in other words.", sources = new[] { n } }),
        full = Array.Empty<object>(),
    }));

    private static Task<int> RunAsync(DigestHarness harness) =>
        harness.Services.GetServices<IHostedService>().OfType<BookWorker>().Single().RunDueAsync(Ct);

    private async Task<Book> BookAsync(BooksSeed reader)
    {
        await using var context = Db.NewContext();
        return await context.Books.AsNoTracking().OrderByDescending(b => b.Id).FirstAsync(b => b.UserId == reader.UserId, Ct);
    }

    private async Task<List<string>> PiecesAsync(BooksSeed reader)
    {
        await using var context = Db.NewContext();
        return [.. (await new BookPieces(context).ListAsync(reader.UserId, Now, Ct)).Select(p => p.Title)];
    }

    [Fact]
    public async Task A_book_is_written_from_the_outline_and_its_chapters_and_uses_its_pieces_up()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline), .. Checked(2, 1), .. Checked(3)]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Ready, "The whole book", "Two chapters this week.", 1), (book.Status, book.Title, book.Opening, book.Attempts));
        Assert.Null(BookContent.Parse(book.Content!).LeftOut);
        Assert.Equal((Now, new DateOnly(2026, 12, 21)), (book.DueAt, book.BookDate));
        Assert.Contains(book.Cover, BookFiles.Covers.Where(c => c.Offered).Select(c => c.Name));
        Assert.Contains("\"max_tokens\":8000", harness.Handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.True(book.CostUsd > 0);
        Assert.Equal((5 * 1200, 5 * 340), (book.InputTokens, book.OutputTokens));
        Assert.Equal(5, harness.Handler.Requests.Count);
        using (var check = JsonDocument.Parse(harness.Handler.Requests[2].Body))
        {
            var system = check.RootElement.GetProperty("system");
            Assert.Equal(
                (BookPrompt.CheckSystem, 16_000),
                (system.ValueKind == JsonValueKind.String ? system.GetString() : system[0].GetProperty("text").GetString(),
                    check.RootElement.GetProperty("max_tokens").GetInt32()));
        }

        Assert.All(BookContent.Parse(book.Content!).Chapters, c => Assert.True(c.Checked));
        Assert.DoesNotContain(harness.Logs.Lines, m => m.Contains("was not checked", StringComparison.Ordinal));
        await using var context = Db.NewContext();
        Assert.Equal(
            ["canary two", "canary one", "canary three"],
            await context.BookSources.OrderBy(s => s.Number).Select(s => s.Title).ToListAsync(Ct));
        Assert.Empty(await PiecesAsync(reader));
        var settings = (await reader.SettingsAsync())!;
        Assert.Equal(Now.AddDays(7), settings.NextAt);
        Assert.Null(settings.LockedUntil);
        Assert.DoesNotContain(harness.Handler.Requests, r => r.Body.Contains("https://", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Logs.Lines, m => m.Contains("canary", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("a@kindle.com", 1)]
    [InlineData(null, 0)]
    public async Task A_book_that_becomes_ready_leaves_one_send_when_the_reader_has_a_Kindle(string? address, int sends)
    {
        await TestMail.ConnectAsync(Db);
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE book_settings SET kindle_address = {address} WHERE user_id = {reader.UserId}");
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline), .. Checked(2, 1), .. Checked(3)]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        await using var context = Db.NewContext();
        var rows = await context.BookSends.ToListAsync(Ct);
        Assert.Equal(sends, rows.Count);
        Assert.All(rows, s => Assert.Equal(
            (reader.UserId, (long?)book.Id, BookSendKind.Book, address, BookSendStatus.Pending),
            (s.UserId, s.BookId, s.Kind, s.ToAddress, s.Status)));
    }

    [Fact]
    public async Task A_chapter_that_fails_twice_is_left_out_and_its_pieces_wait()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer(_outline), DigestHarness.Answer("no json"), DigestHarness.Answer("no json"), .. Checked(3)]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Ready, "Second"), (book.Status, book.Title));
        Assert.Null(book.Opening);
        Assert.Equal(2, BookContent.Parse(book.Content!).LeftOut);
        Assert.Equal(["canary one", "canary two"], await PiecesAsync(reader));
    }

    [Theory]
    [InlineData("https://user:pw@site.example/a")]
    [InlineData("javascript:alert(1)")]
    public async Task Only_a_web_address_is_stored_with_a_source(string address)
    {
        await ReaderAsync(address);
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        await using var context = Db.NewContext();
        var urls = await context.BookSources.OrderBy(s => s.Number).Select(s => s.Url).ToListAsync(Ct);
        Assert.Equal(3, urls.Count);
        Assert.StartsWith("https://slowmiles.example/", urls[0], StringComparison.Ordinal);
        Assert.Null(urls[2]);
    }

    [Fact]
    public async Task A_used_address_is_not_a_piece_again_also_when_the_reader_saves_it()
    {
        const string url = "https://site.example/pick";
        var reader = await ReaderAsync(url);
        await PickAsync(reader, "same address", url);
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);
        await PickAsync(reader, "picked by a later digest", url);

        Assert.Empty(await PiecesAsync(reader));
        await reader.SaveAsync("saved later", Now, url);
        Assert.Empty(await PiecesAsync(reader));
    }

    [Fact]
    public async Task The_other_pick_of_a_used_address_does_not_come_back_once_the_used_one_is_gone()
    {
        const string url = "https://site.example/pick";
        var reader = await ReaderAsync(url);
        await PickAsync(reader, "same address", url);
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);
        // The address of a used pick is read from its article, so only the exclusion still holds the other pick back.
        await reader.Reader.SqlAsync(
            $"DELETE FROM items WHERE id IN (SELECT p.item_id FROM picks p JOIN book_sources b ON b.kind = 'pick' AND b.source_id = p.id)");

        Assert.Empty(await PiecesAsync(reader));
    }

    [Fact]
    public async Task Turned_off_during_a_run_stops_it_and_keeps_its_cost()
    {
        var reader = await ReaderAsync();
        var stopped = false;
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline) with
        {
            Before = async () =>
            {
                await using var context = Db.NewContext();
                stopped = await new BookStore(context, new BookPieces(context), TimeProvider.System).TurnOffAsync(reader.UserId, Ct);
            },
        }]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.True(stopped);
        Assert.Equal((BookStatus.Failed, BookStore.Stopped, BookDay.MaxAttempts), (book.Status, book.Problem, book.Attempts));
        Assert.Null(book.Content);
        Assert.True(book.CostUsd > 0);
        Assert.Single(harness.Handler.Requests);
        Assert.Equal(3, (await PiecesAsync(reader)).Count);
    }

    [Fact]
    public async Task A_day_changed_during_the_run_counts_for_the_next_book()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline) with
        {
            Before = () => reader.Reader.SqlAsync($"UPDATE book_settings SET day_of_week = 3 WHERE user_id = {reader.UserId}"),
        }, .. Checked(1, 2), .. Checked(3)]);

        await RunAsync(harness);

        Assert.Equal(Now.AddDays(9), (await reader.SettingsAsync())!.NextAt); // the first Wednesday a week after this Monday
    }

    [Fact]
    public async Task A_failed_book_is_tried_the_next_two_mornings_and_then_by_hand_twice_a_day()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Enumerable.Repeat(DigestHarness.Answer("no json"), 5));

        for (var run = 1; run <= 3; run++)
        {
            await RunAsync(harness);
            var book = await BookAsync(reader);
            var next = (await reader.SettingsAsync())!.NextAt;
            Assert.Equal((run, BookStatus.Failed, AiErrorKinds.BadModelAnswer), (book.Attempts, book.Status, book.Problem));
            Assert.Equal((run * 1200, run * 340), (book.InputTokens, book.OutputTokens));
            Assert.True(book.CostUsd > 0);
            Assert.Equal(run < 3 ? Now.AddDays(run) : Now.AddDays(7), next);
            if (run < 3)
            {
                harness.Clock.SetUtcNow(next!.Value);
            }
        }

        async Task<bool> AskAsync()
        {
            await using var context = Db.NewContext();
            return await new BookRetry(context, new BookPieces(context), harness.Clock).AskAsync(reader.UserId, Ct);
        }

        Assert.True(await AskAsync());
        Assert.False(await AskAsync());
        await RunAsync(harness);
        Assert.True(await AskAsync());
        await RunAsync(harness);
        Assert.False(await AskAsync());
        Assert.True(BookRetry.AtLimit((await reader.SettingsAsync())!, harness.Clock.GetUtcNow()));
        Assert.Equal(5, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task Two_workers_write_one_book()
    {
        await ReaderAsync();
        using var one = DigestHarness.Create(Db, Whole());
        using var two = DigestHarness.Create(Db, Whole());

        var claimed = await Task.WhenAll(RunAsync(one), RunAsync(two));

        Assert.Equal(1, claimed.Sum());
        await using var context = Db.NewContext();
        Assert.Equal(1, await context.Books.CountAsync(Ct));
        Assert.Equal(5, one.Handler.Requests.Count + two.Handler.Requests.Count);
    }

    [Fact]
    public async Task Too_few_pieces_are_skipped_without_a_call()
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE book_settings SET minimum = 5 WHERE user_id = {reader.UserId}");
        using var harness = DigestHarness.Create(Db, []);
        harness.Clock.SetUtcNow(Now.AddHours(20)); // the host was off, and it is Tuesday

        await RunAsync(harness);

        var settings = (await reader.SettingsAsync())!;
        Assert.Equal((Now, Now.AddDays(7)), (settings.LastSkippedAt!.Value, settings.NextAt!.Value));
        await using var context = Db.NewContext();
        Assert.Empty(await context.Books.ToListAsync(Ct));
    }

    private static StubStep NoFlags => DigestHarness.Answer("""{"flags":[]}""");

    /// <summary>A chapter's answer and a check that finds nothing.</summary>
    private static StubStep[] Checked(params int[] sources) => [Chapter(sources), NoFlags];

    private static StubStep[] Whole() => [DigestHarness.Answer(_outline), .. Checked(1, 2), .. Checked(3)];

    private async Task<List<BookSource>> SourcesAsync()
    {
        await using var context = Db.NewContext();
        return await context.BookSources.AsNoTracking().OrderBy(x => x.Number).ToListAsync(Ct);
    }

    private async Task<bool> AskAsync(BooksSeed reader, TimeProvider clock)
    {
        await using var context = Db.NewContext();
        return await new BookRetry(context, new BookPieces(context), clock).AskAsync(reader.UserId, Ct);
    }

    private async Task AskedAtAsync(BooksSeed reader, params DateTimeOffset[] times)
    {
        await using var context = Db.NewContext();
        var asked = times.ToList();
        await context.BookSettings.Where(s => s.UserId == reader.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AskedAt, asked), Ct);
    }

    private static async Task FailedBookAsync(BooksSeed reader, short attempts, BookStatus status = BookStatus.Failed)
    {
        await reader.Reader.SqlAsync($"UPDATE book_settings SET last_book_day = {DateOnly.FromDateTime(Now.UtcDateTime)} WHERE user_id = {reader.UserId}");
        await reader.Reader.SqlAsync(
            $"INSERT INTO books (user_id, status, due_at, book_date, attempts, created_at, words, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cost_usd) VALUES ({reader.UserId}, {status.ToString().ToLowerInvariant()}, {Now}, {DateOnly.FromDateTime(Now.UtcDateTime)}, {attempts}, {Now}, 0, 0, 0, 0, 0, 0)");
    }

    [Fact]
    public async Task Only_the_pieces_go_to_the_provider()
    {
        await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        Assert.Equal(5, harness.Handler.Requests.Count);
        Assert.All(harness.Handler.Requests, r => Assert.DoesNotContain("@example.test", r.Body, StringComparison.Ordinal));
        Assert.All(harness.Handler.Requests, r => Assert.DoesNotContain("://site.example", r.Body, StringComparison.Ordinal));
        Assert.All(harness.Handler.Requests, r => Assert.DoesNotContain("slowmiles.example/", r.Body, StringComparison.Ordinal));
        Assert.Equal(["number", "title", "site", "only_for_full", "about"], Keys(harness.UserMessage(0)));
        Assert.Equal(["number", "title", "site", "kind", "only_for_full", "text"], Keys(harness.UserMessage(1)));

        static IEnumerable<string> Keys(string message)
        {
            var start = message.IndexOf("<pieces>\n", StringComparison.Ordinal) + "<pieces>\n".Length;
            using var pieces = JsonDocument.Parse(message[start..message.IndexOf("\n</pieces>", StringComparison.Ordinal)]);
            return [.. pieces.RootElement[0].EnumerateObject().Select(p => p.Name)];
        }
    }

    [Theory]
    [InlineData(3, true)] // the oldest leaves in 3 days, before the next book
    [InlineData(20, false)]
    public async Task A_thin_week_is_written_when_a_piece_would_leave_before_the_next_book(int leavesIn, bool written)
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE book_settings SET minimum = 5 WHERE user_id = {reader.UserId}");
        await reader.Reader.SqlAsync($"UPDATE saves SET saved_at = {Now.AddDays(leavesIn - 28)} WHERE title = 'canary one'");
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        Assert.Equal(written ? 5 : 0, harness.Handler.Requests.Count);
        Assert.Equal(written, (await SourcesAsync()).Count == 3);
    }

    [Fact]
    public async Task A_cut_chapter_is_not_asked_again()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer(_outline), StubStep.Respond("complete-max-tokens"), .. Checked(3)]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Ready, 2), (book.Status, BookContent.Parse(book.Content!).LeftOut));
        Assert.Equal(4, harness.Handler.Requests.Count);
    }

    [Theory]
    [InlineData("complete-max-tokens", AiErrorKinds.AnswerTruncated, 1)]
    [InlineData("complete-refusal", AiErrorKinds.AiRefused, 1)]
    [InlineData("error-billing", AiErrorKinds.AiQuotaExhausted, 1)]
    [InlineData("error-invalid-key", AiErrorKinds.KeyInvalid, 1)]
    [InlineData("error-permission-denied", AiErrorKinds.AiPermissionDenied, 1)]
    [InlineData("rate-limited-long", AiErrorKinds.AiRateLimited, 1)] // a wait of two minutes is not worth it
    [InlineData("network", AiErrorKinds.AiError, 1)]
    [InlineData("timeout", AiErrorKinds.Timeout, 1)] // never sent again: it may be billed
    [InlineData("no-key", AiErrorKinds.NoKey, 0)]
    [InlineData("unreadable", AiErrorKinds.KeyUnreadable, 0)]
    public async Task A_book_that_cannot_be_written_has_a_fixed_problem(string step, string problem, int requests)
    {
        var reader = await ReaderAsync();
        if (step == "no-key")
        {
            await reader.Reader.SqlAsync($"DELETE FROM api_keys");
        }

        if (step == "unreadable")
        {
            await reader.Reader.SqlAsync($"UPDATE api_keys SET ciphertext = '\\x01'");
        }

        using var harness = DigestHarness.Create(Db, [step switch
        {
            "rate-limited-long" => DigestHarness.RateLimited("120"),
            "network" => StubStep.NetworkFailure(),
            "timeout" => DigestHarness.Answer("") with { Before = () => throw new TaskCanceledException() },
            "no-key" or "unreadable" => DigestHarness.Answer(_outline),
            _ => StubStep.Respond(step),
        }]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Failed, problem), (book.Status, book.Problem));
        Assert.Null(book.Content);
        Assert.Equal(requests, harness.Handler.Requests.Count);
        Assert.Equal(step is "error-invalid-key" or "unreadable" ? ApiKeyStatus.Invalid : ApiKeyStatus.Valid,
            (await ApiKeyRows.ReadAsync(Db))?.Status ?? ApiKeyStatus.Valid);
        Assert.Equal(Now.AddDays(1), (await reader.SettingsAsync())!.NextAt);
        Assert.Equal(3, (await PiecesAsync(reader)).Count);
    }

    [Theory]
    [InlineData("error-rate-limited", "5")]
    [InlineData("error-overloaded", null)]
    [InlineData("error-server", null)]
    public async Task A_busy_provider_gets_one_more_request(string fixture, string? retryAfter)
    {
        var reader = await ReaderAsync();
        var busy = retryAfter is null ? StubStep.Respond(fixture) : DigestHarness.RateLimited(retryAfter);
        var clock = new WaitsClock(Now, TimeSpan.FromSeconds(5));
        using var harness = DigestHarness.Create(Db, [busy, .. Whole()], clock: clock);

        var run = RunAsync(harness);
        for (var i = 0; i < 1000 && clock.Waits.Count == 0; i++)
        {
            await Task.Delay(10, Ct);
        }

        clock.Advance(TimeSpan.FromSeconds(5));
        await run;

        Assert.Equal(BookStatus.Ready, (await BookAsync(reader)).Status);
        Assert.Equal(6, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task No_credit_at_the_second_chapter_leaves_a_book_with_one_chapter()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer(_outline), .. Checked(1, 2), StubStep.Respond("error-billing")]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Ready, 1), (book.Status, BookContent.Parse(book.Content!).LeftOut));
        Assert.Equal(4, harness.Handler.Requests.Count);
        Assert.Equal(["canary three"], await PiecesAsync(reader));

        // A book with a chapter is finished: the days on which a failed one is tried again send nothing.
        for (var day = 0; day < 2; day++)
        {
            harness.Clock.Advance(TimeSpan.FromDays(1));
            await RunAsync(harness);
        }

        Assert.Equal(4, harness.Handler.Requests.Count);
    }

    // What is paid here: the run that takes over starts from the outline, as finished chapters are not stored. The one
    // that lost its claim sends nothing after the call it was in.
    [Fact]
    public async Task A_run_whose_lease_ended_and_was_taken_sends_nothing_more()
    {
        var reader = await ReaderAsync();
        using var second = DigestHarness.Create(Db, Whole(), clock: new FakeTimeProvider(Now + BookRun.Lease + TimeSpan.FromMinutes(1)));
        var taken = 0;
        using var first = DigestHarness.Create(
            Db, [DigestHarness.Answer(_outline), Chapter(1, 2) with { Before = async () => taken = await RunAsync(second) }]);

        await RunAsync(first);

        Assert.Equal(1, taken);
        Assert.Equal((2, 5), (first.Handler.Requests.Count, second.Handler.Requests.Count));
        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Ready, 7 * 1200), (book.Status, book.InputTokens));
        await using var context = Db.NewContext();
        Assert.Equal(1, await context.Books.CountAsync(Ct));
    }

    [Fact]
    public async Task A_press_while_the_book_is_being_written_starts_nothing()
    {
        var reader = await ReaderAsync();
        bool? pressed = null;
        using var harness = DigestHarness.Create(
            Db,
            [
                DigestHarness.Answer(_outline),
                Chapter(1, 2) with { Before = async () => pressed = await AskAsync(reader, new FakeTimeProvider(Now)) },
                NoFlags,
                .. Checked(3),
            ]);

        await RunAsync(harness);
        await RunAsync(harness);

        Assert.False(pressed);
        Assert.Empty((await reader.SettingsAsync())!.AskedAt);
        Assert.Equal(5, harness.Handler.Requests.Count);
    }

    // The database keeps whole microseconds. A lease that differs from the stored one would lose a paid book.
    [Fact]
    public async Task A_clock_between_two_microseconds_keeps_the_claim()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Whole(), clock: new FakeTimeProvider(Now.AddTicks(3)));

        await RunAsync(harness);

        Assert.Equal(5, harness.Handler.Requests.Count);
        Assert.Equal(BookStatus.Ready, (await BookAsync(reader)).Status);
    }

    [Fact]
    public async Task A_run_that_lost_its_lease_stores_nothing_but_its_cost()
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE book_settings SET kindle_address = 'a@kindle.com' WHERE user_id = {reader.UserId}");
        var taken = () => reader.Reader.SqlAsync(
            $"UPDATE book_settings SET locked_until = {Now.AddMinutes(30)} WHERE user_id = {reader.UserId}");
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer(_outline), .. Checked(1, 2), Chapter(3), NoFlags with { Before = taken }]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Writing, (string?)null, 5 * 1200), (book.Status, book.Title, book.InputTokens));
        Assert.True(book.CostUsd > 0);
        Assert.Empty(await SourcesAsync());
        await using var context = Db.NewContext();
        Assert.Empty(await context.BookSends.ToListAsync(Ct));
        Assert.Empty(await reader.ExclusionsAsync());
        var settings = (await reader.SettingsAsync())!;
        Assert.Equal((Now, Now.AddMinutes(30)), (settings.NextAt!.Value, settings.LockedUntil!.Value));
    }

    private const string _wrong = "All of them did it, as canary claim says.";
    private static readonly int[] _firstPiece = [1];

    private static StubStep Written(params string[] paragraphs) => DigestHarness.Answer(JsonSerializer.Serialize(new
    {
        blocks = paragraphs.Select(t => new { text = t, sources = _firstPiece }),
        full = Array.Empty<object>(),
    }));

    private static StubStep Flags(params (int N, string Claim, string? Text)[] flags) => DigestHarness.Answer(JsonSerializer.Serialize(new
    {
        flags = flags.Select(f => new { n = f.N, claim = f.Claim, why = "canary why", text = f.Text }),
    }));

    [Fact]
    public async Task A_flagged_paragraph_is_corrected_and_the_log_and_the_book_hold_nothing_of_the_flag()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db,
        [
            DigestHarness.Answer(_outline),
            Written("One.", _wrong, "Three.", "Four."),
            Flags((2, "canary claim", "Some of them did it."), (3, "not in it", "canary text")),
            .. Checked(3),
        ]);

        await RunAsync(harness);

        var content = (await BookAsync(reader)).Content!;
        var chapters = BookContent.Parse(content).Chapters;
        Assert.Equal(["One.", "Some of them did it.", "Three.", "Four."], chapters[0].Blocks.Select(b => b.Text!));
        Assert.All(chapters, c => Assert.True(c.Checked));
        Assert.DoesNotContain("canary claim", content, StringComparison.Ordinal);
        Assert.DoesNotContain("canary why", content, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Logs.Lines, m => m.Contains("canary", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("complete-max-tokens", AiErrorKinds.AnswerTruncated, 5)]
    [InlineData("complete-refusal", AiErrorKinds.AiRefused, 5)]
    [InlineData("no-json", AiErrorKinds.BadModelAnswer, 5)]
    [InlineData("network", AiErrorKinds.AiError, 5)]
    [InlineData("timeout", AiErrorKinds.Timeout, 5)]
    [InlineData("busy-twice", AiErrorKinds.AiRateLimited, 6)]
    public async Task A_check_without_an_answer_leaves_the_chapter_as_written_and_marked(string step, string problem, int requests)
    {
        var reader = await ReaderAsync();
        StubStep[] check = step switch
        {
            "no-json" => [DigestHarness.Answer("canary: nothing to flag")],
            "network" => [StubStep.NetworkFailure()],
            "timeout" => [DigestHarness.Answer("") with { Before = () => throw new TaskCanceledException() }],
            "busy-twice" => [DigestHarness.RateLimited("5"), DigestHarness.RateLimited("5")],
            _ => [StubStep.Respond(step)],
        };
        var clock = new WaitsClock(Now, TimeSpan.FromSeconds(5));
        using var harness = DigestHarness.Create(
            Db, [DigestHarness.Answer(_outline), Chapter(1, 2), .. check, .. Checked(3)], clock: clock);

        var run = RunAsync(harness);
        if (step == "busy-twice")
        {
            for (var i = 0; i < 1000 && clock.Waits.Count == 0; i++)
            {
                await Task.Delay(10, Ct);
            }

            clock.Advance(TimeSpan.FromSeconds(5));
        }

        await run;

        var book = await BookAsync(reader);
        var content = BookContent.Parse(book.Content!);
        Assert.Equal((BookStatus.Ready, (int?)null), (book.Status, content.LeftOut));
        Assert.Equal("False,True", string.Join(',', content.Chapters.Select(c => c.Checked)));
        Assert.Equal(requests, harness.Handler.Requests.Count);
        var line = Assert.Single(harness.Logs.Lines, m => m.Contains("was not checked", StringComparison.Ordinal));
        Assert.Contains($"Chapter 1 of book {book.Id} of user {reader.UserId} was not checked: {problem}", line, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Logs.Lines, m => m.Contains("canary", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("error-billing", AiErrorKinds.AiQuotaExhausted)]
    [InlineData("error-invalid-key", AiErrorKinds.KeyInvalid)]
    [InlineData("error-permission-denied", AiErrorKinds.AiPermissionDenied)]
    public async Task An_error_that_no_next_call_can_pass_keeps_the_chapter_and_ends_the_run(string step, string problem)
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline), Chapter(1, 2), StubStep.Respond(step)]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        var content = BookContent.Parse(book.Content!);
        Assert.Equal((BookStatus.Ready, 1), (book.Status, content.LeftOut));
        Assert.False(Assert.Single(content.Chapters).Checked);
        Assert.Equal(3, harness.Handler.Requests.Count);
        Assert.Contains(harness.Logs.Lines, m => m.Contains($"was not checked: {problem}", StringComparison.Ordinal));
        Assert.Equal(step == "error-invalid-key" ? ApiKeyStatus.Invalid : ApiKeyStatus.Valid,
            (await ApiKeyRows.ReadAsync(Db))!.Status);
    }

    [Fact]
    public async Task A_chapter_that_the_check_leaves_out_is_not_written_again_and_its_pieces_wait()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db,
        [
            DigestHarness.Answer(_outline),
            Written("One.", "Two.", "Three.", "Four."),
            Flags((1, "One", null), (2, "Two", null), (3, "Three", null)),
            .. Checked(3),
        ]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        var content = BookContent.Parse(book.Content!);
        Assert.Equal((BookStatus.Ready, 2, "Second"), (book.Status, content.LeftOut, Assert.Single(content.Chapters).Title));
        Assert.Equal(5, harness.Handler.Requests.Count);
        Assert.Equal(["canary one", "canary two"], await PiecesAsync(reader));
    }

    [Fact]
    public async Task A_book_whose_chapters_are_all_left_out_by_the_check_fails()
    {
        var reader = await ReaderAsync();
        var drop = Flags((1, "piece says", null));
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline), Chapter(1), drop, Chapter(3), drop]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Failed, AiErrorKinds.BadModelAnswer), (book.Status, book.Problem));
        Assert.Null(book.Content);
        Assert.Equal(5 * 1200, book.InputTokens);
        Assert.Equal(3, (await PiecesAsync(reader)).Count);
    }

    [Fact]
    public async Task A_check_that_was_billed_and_gave_nothing_is_in_the_cost()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db,
            [DigestHarness.Answer(_outline), Chapter(1, 2), DigestHarness.Answer("no json", 7000, 10), .. Checked(3)]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal(4 * 1200 + 7000, book.InputTokens);
        Assert.Equal(4 * 340 + 10, book.OutputTokens);
    }

    [Fact]
    public async Task Turned_off_during_a_check_nothing_more_is_sent()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db,
        [
            DigestHarness.Answer(_outline),
            Chapter(1, 2),
            NoFlags with
            {
                Before = async () =>
                {
                    await using var context = Db.NewContext();
                    await new BookStore(context, new BookPieces(context), TimeProvider.System).TurnOffAsync(reader.UserId, Ct);
                },
            },
        ]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal((BookStatus.Failed, BookStore.Stopped, 3 * 1200), (book.Status, book.Problem, book.InputTokens));
        Assert.Null(book.Content);
        Assert.Equal(3, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task A_run_that_lost_its_lease_during_the_outline_makes_no_further_call()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline) with
        {
            Before = () => reader.Reader.SqlAsync(
                $"UPDATE book_settings SET locked_until = {Now.AddMinutes(30)} WHERE user_id = {reader.UserId}"),
        }]);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Null(book.Content); // not even the chapter titles
        Assert.True(book.CostUsd > 0);
        Assert.Single(harness.Handler.Requests);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public async Task A_book_that_a_restart_cut_off_is_written_again_and_a_fourth_time_fails_without_a_call(int attempts, bool written)
    {
        var reader = await ReaderAsync();
        await FailedBookAsync(reader, (short)attempts, BookStatus.Writing);
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        var book = await BookAsync(reader);
        Assert.Equal(written ? (BookStatus.Ready, null) : (BookStatus.Failed, AiErrorKinds.Abandoned), (book.Status, book.Problem));
        Assert.Equal(attempts + 1, book.Attempts);
        Assert.Equal(written ? 5 : 0, harness.Handler.Requests.Count);
        await using var context = Db.NewContext();
        Assert.Equal(1, await context.Books.CountAsync(Ct));
    }

    [Fact]
    public async Task A_suspended_reader_is_not_claimed()
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE users SET status = 'suspended' WHERE id = {reader.UserId}");
        using var harness = DigestHarness.Create(Db, Whole());

        Assert.Equal(0, await RunAsync(harness));
        Assert.Empty(harness.Handler.Requests);
    }

    [Fact]
    public async Task A_reader_suspended_during_the_outline_gets_no_second_request()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline) with
        {
            Before = () => reader.Reader.SqlAsync($"UPDATE users SET status = 'suspended' WHERE id = {reader.UserId}"),
        }]);

        await RunAsync(harness);

        Assert.Single(harness.Handler.Requests);
        Assert.Empty(await SourcesAsync());
    }

    [Fact]
    public async Task A_second_worker_claims_nothing_while_the_first_writes_however_slow_the_calls_are()
    {
        await ReaderAsync();
        var clock = new FakeTimeProvider(Now);

        // A call takes up to 10 minutes. The second worker looks 21 minutes after the claim, during the second call.
        using var two = DigestHarness.Create(Db, Whole(), clock: new FakeTimeProvider(Now.AddMinutes(21)));
        var claimed = -1;
        using var one = DigestHarness.Create(
            Db,
            [
                DigestHarness.Answer(_outline) with { Before = () => Task.Run(() => clock.Advance(TimeSpan.FromMinutes(10))) },
                Chapter(1, 2) with { Before = async () => claimed = await RunAsync(two) },
                NoFlags,
                .. Checked(3),
            ],
            clock: clock);

        await RunAsync(one);

        Assert.Equal(0, claimed);
        Assert.Empty(two.Handler.Requests);
    }

    [Fact]
    public async Task A_pick_with_the_address_of_a_used_save_stays_out_after_the_save_is_deleted()
    {
        const string url = "https://site.example/both";
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE saves SET url = {url}, canonical_url = {url} WHERE title = 'canary one'");
        await PickAsync(reader, "picked too", url);
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);
        await reader.Reader.SqlAsync($"DELETE FROM saves");

        Assert.Equal(BookStatus.Ready, (await BookAsync(reader)).Status);
        Assert.Empty(await PiecesAsync(reader));
    }

    [Fact]
    public async Task The_button_works_again_after_a_day_and_two_presses_at_once_start_one_run()
    {
        var reader = await ReaderAsync();
        await FailedBookAsync(reader, 3);
        await AskedAtAsync(reader, Now.AddHours(-23), Now.AddHours(-2));
        var clock = new FakeTimeProvider(Now);
        Assert.False(await AskAsync(reader, clock));
        clock.Advance(TimeSpan.FromHours(2));

        var presses = await Task.WhenAll(AskAsync(reader, clock), AskAsync(reader, clock));

        Assert.Single(presses, started => started);
        Assert.Equal(
            [Now.AddHours(-2), Now.AddHours(2)], (await reader.SettingsAsync())!.AskedAt);
    }

    [Fact]
    public async Task A_run_that_crashes_logs_no_title_and_no_text()
    {
        await ReaderAsync();
        await using (var context = Db.NewContext())
        {
            // The database refuses the sources, and its error holds the row.
            await context.Database.ExecuteSqlRawAsync(
                "ALTER TABLE book_sources ADD CONSTRAINT refuse CHECK (title NOT LIKE 'canary%')", Ct);
        }

        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        Assert.Contains(harness.Logs.Lines, m => m.Contains("crashed", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Logs.Lines, m => m.Contains("canary", StringComparison.Ordinal));
        Assert.Empty(await SourcesAsync());
    }

    [Fact]
    public async Task No_call_starts_after_thirty_minutes()
    {
        var reader = await ReaderAsync();
        var clock = new FakeTimeProvider(Now);
        using var harness = DigestHarness.Create(
            Db,
            [
                DigestHarness.Answer(_outline),
                Chapter(1, 2) with { Before = () => Task.Run(() => clock.Advance(TimeSpan.FromMinutes(31))) },
                Chapter(3),
            ],
            clock: clock);

        await RunAsync(harness);

        var book = await BookAsync(reader);
        var content = BookContent.Parse(book.Content!);
        Assert.Equal((BookStatus.Ready, 1), (book.Status, content.LeftOut));
        Assert.False(Assert.Single(content.Chapters).Checked); // its check was not sent either
        Assert.Contains(harness.Logs.Lines, m => m.Contains("was not checked: timeout", StringComparison.Ordinal));
        Assert.Equal(2, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task The_stored_book_holds_only_what_passed_and_points_at_its_sources()
    {
        const string spoken = "the bill went up before it went down";
        const string intro = "Intro 😀 by the owner.";
        var reader = await ReaderAsync();
        var video = $"{intro} {spoken} {Text("the video")}";

        // As the Saves slice stores a video: where each segment starts, in code points, and its second.
        var second = intro.EnumerateRunes().Count() + 1;
        var segments = $"[[0,0],[{second},754],[{second + spoken.Length + 1},900]]";
        await reader.Reader.SqlAsync($"UPDATE saves SET kind = 'video' WHERE title = 'canary one'");
        await using (var context = Db.NewContext())
        {
            var save = context.Saves.Where(s => s.Title == "canary one").Select(s => s.Id);
            await context.SaveTexts.Where(x => save.Contains(x.SaveId))
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Text, video).SetProperty(x => x.Segments, segments), Ct);
        }

        await reader.Reader.SqlAsync($"UPDATE items SET text = 'Too short to write from.' WHERE title = 'canary three'");

        var answer = $$"""
            {"blocks":[
              {"text":"Both say the same.","sources":[2,1]},
              {"text":"One of them adds a detail.","sources":[2]},
              {"quote":"{{spoken}}","source":1},
              {"quote":"the bill went down before it went up","source":1},
              {"text":"It cost 99 euros.","sources":[2]}],
             "full":[{"source":3,"why":"A short list."}]}
            """;
        using var harness = DigestHarness.Create(
            Db,
            [
                DigestHarness.Answer("""{"title":"T","opening":"O","chapters":[{"title":"A","pieces":[1,2,3]}]}"""),
                DigestHarness.Answer(answer),
                NoFlags,
            ]);

        await RunAsync(harness);

        var chapter = Assert.Single(BookContent.Parse((await BookAsync(reader)).Content!).Chapters);
        Assert.Collection(
            chapter.Blocks,
            b => Assert.Equal("1,2", string.Join(',', b.Sources!)),
            b => Assert.Equal("1", string.Join(',', b.Sources!)),
            b => Assert.Equal((spoken, 2, 754), (b.Quote, b.Source!.Value, b.Seconds!.Value)));
        Assert.Equal(3, Assert.Single(chapter.Full).Source);
        Assert.Equal("canary two, canary one, canary three", string.Join(", ", (await SourcesAsync()).Select(x => x.Title)));
    }

    private Task SaveFormAsync(BooksSeed reader, DigestHarness harness, short day = 1, int hour = 7) => StoreAsync(
        harness, store => store.SaveAsync(reader.UserId, day, new TimeOnly(hour, 0), 3, Ct));

    private async Task StoreAsync(DigestHarness harness, Func<BookStore, Task> act)
    {
        await using var context = Db.NewContext();
        await act(new BookStore(context, new BookPieces(context), harness.Clock));
    }

    private async Task<string> BooksAsync(BooksSeed reader)
    {
        await using var context = Db.NewContext();
        return string.Join(", ", (await context.Books.AsNoTracking().Where(b => b.UserId == reader.UserId).OrderBy(b => b.Id).ToListAsync(Ct))
            .Select(b => FormattableString.Invariant($"{b.BookDate:ddd d} {b.Status} {b.Attempts}")));
    }

    private static IEnumerable<StubStep> Bad(int count) => Enumerable.Repeat(DigestHarness.Answer("no json"), count);

    [Theory]
    [InlineData(1, 7)] // nothing changed
    [InlineData(4, 20)]
    public async Task Saving_the_form_neither_cancels_nor_adds_a_retry(short day, int hour)
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Bad(4));

        var tries = new List<DateOnly>();

        // An hourly pass for a week, and the form saved after each one.
        for (var h = 0; h < 7 * 24; h++)
        {
            if (await RunAsync(harness) > 0)
            {
                tries.Add(DateOnly.FromDateTime(harness.Clock.GetUtcNow().UtcDateTime));
            }

            await SaveFormAsync(reader, harness, day, hour);
            harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal("Mon 21 Failed 3", await BooksAsync(reader));
        Assert.Equal([new(2026, 12, 21), new(2026, 12, 22), new(2026, 12, 23)], tries);
    }

    [Fact]
    public async Task An_old_book_asked_for_by_hand_does_not_take_the_place_of_this_weeks()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [.. Whole(), .. Whole()]);
        await FailedBookAsync(reader, 3);
        await reader.Reader.SqlAsync($"UPDATE book_settings SET next_at = {Now.AddDays(7)} WHERE user_id = {reader.UserId}");
        harness.Clock.SetUtcNow(Now.AddDays(7).AddHours(1)); // this week's book is due and still waits for its turn
        foreach (var title in new[] { "canary four", "canary five", "canary six" })
        {
            await SaveAsync(reader, title, 1);
        }

        Assert.True(await AskAsync(reader, harness.Clock));
        await RunAsync(harness);
        Assert.Equal("Mon 21 Ready 3", await BooksAsync(reader));
        await RunAsync(harness);

        Assert.EndsWith(", Mon 28 Ready 1", await BooksAsync(reader), StringComparison.Ordinal);
        Assert.Equal(Now.AddDays(14), (await reader.SettingsAsync())!.NextAt);
    }

    [Fact]
    public async Task A_host_that_was_off_goes_on_with_the_same_book()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Bad(4));
        await RunAsync(harness);

        harness.Clock.SetUtcNow(Now.AddDays(3).AddHours(2));
        for (var day = 0; day < 4; day++)
        {
            await RunAsync(harness);
            harness.Clock.Advance(TimeSpan.FromHours(23));
        }

        Assert.Equal("Mon 21 Failed 3", await BooksAsync(reader));
        Assert.Equal(Now.AddDays(7), (await reader.SettingsAsync())!.NextAt);
    }

    [Fact]
    public async Task A_book_day_that_passed_while_the_host_was_off_is_the_books_date()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Whole());
        harness.Clock.SetUtcNow(Now.AddDays(9));

        await RunAsync(harness);

        Assert.Equal("Mon 28 Ready 1", await BooksAsync(reader));
        Assert.Equal(Now.AddDays(14), (await reader.SettingsAsync())!.NextAt);
    }

    [Theory]
    [InlineData(1, 20, 7 * 24 + 13)]
    [InlineData(3, 7, 9 * 24)]
    public async Task A_new_day_or_time_after_the_book_gives_no_second_one_and_no_skipped_week(short day, int hour, int hoursToNext)
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Whole());
        await RunAsync(harness);
        for (var i = 0; i < 4; i++)
        {
            await SaveAsync(reader, $"canary new {i}", 0);
        }

        await SaveFormAsync(reader, harness, day, hour);
        for (var h = 0; h < 6 * 24; h++)
        {
            await RunAsync(harness);
            harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal("Mon 21 Ready 1", await BooksAsync(reader));
        var settings = (await reader.SettingsAsync())!;
        Assert.Equal((null, Now.AddHours(hoursToNext)), (settings.LastSkippedAt, settings.NextAt!.Value));
    }

    [Fact]
    public async Task A_deleted_book_was_still_this_weeks_book()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Whole());
        await RunAsync(harness);
        await reader.Reader.SqlAsync($"DELETE FROM books WHERE user_id = {reader.UserId}");

        await StoreAsync(harness, store => store.TurnOffAsync(reader.UserId, Ct));
        await StoreAsync(harness, store => store.TurnOnAsync(reader.UserId, Ct));
        await SaveFormAsync(reader, harness, 2);

        Assert.Equal(Now.AddDays(8), (await reader.SettingsAsync())!.NextAt);
    }

    /// <summary>Off and on again ends the waiting try, so a new day counts at once.</summary>
    [Fact]
    public async Task Turning_the_book_off_forgets_the_waiting_retry()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [DigestHarness.Answer("no book here")]);
        await RunAsync(harness);
        Assert.True((await reader.SettingsAsync())!.Retrying);

        await StoreAsync(harness, store => store.TurnOffAsync(reader.UserId, Ct));
        await StoreAsync(harness, store => store.TurnOnAsync(reader.UserId, Ct));
        await SaveFormAsync(reader, harness, 2);

        Assert.Equal(Now.AddDays(8), (await reader.SettingsAsync())!.NextAt);
    }

    [Fact]
    public async Task A_book_claimed_after_midnight_has_the_date_of_its_day()
    {
        var reader = await ReaderAsync();
        var due = new DateTimeOffset(2026, 12, 21, 22, 59, 0, TimeSpan.Zero); // Monday 23:59 in Amsterdam
        await reader.Reader.SqlAsync($"UPDATE book_settings SET local_time = {new TimeOnly(23, 59)}, next_at = {due} WHERE user_id = {reader.UserId}");
        using var harness = DigestHarness.Create(Db, Whole());
        harness.Clock.SetUtcNow(due.AddSeconds(75));

        await RunAsync(harness);

        Assert.Equal("Mon 21 Ready 1", await BooksAsync(reader));
    }

    [Fact]
    public async Task A_retry_is_written_from_the_pieces_of_the_first_try()
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE book_settings SET minimum = 5 WHERE user_id = {reader.UserId}");
        await reader.Reader.SqlAsync($"UPDATE saves SET saved_at = {Now.AddDays(-28).AddHours(6)} WHERE title = 'canary one'");
        using var harness = DigestHarness.Create(Db, [.. Bad(1), .. Whole()]);
        await RunAsync(harness);
        await SaveAsync(reader, "canary later", 0);
        await reader.Reader.SqlAsync($"UPDATE saves SET saved_at = {Now.AddHours(2)} WHERE title = 'canary later'");
        harness.Clock.SetUtcNow(Now.AddDays(1));

        await RunAsync(harness);

        Assert.Equal("Mon 21 Ready 2", await BooksAsync(reader));
        Assert.Contains("canary one", harness.UserMessage(1), StringComparison.Ordinal);
        Assert.DoesNotContain("canary later", harness.UserMessage(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Turned_off_and_on_during_a_run_starts_no_other_book_this_week()
    {
        var reader = await ReaderAsync();
        DigestHarness? harness = null;
        harness = DigestHarness.Create(Db, [DigestHarness.Answer(_outline) with
        {
            Before = async () =>
            {
                await StoreAsync(harness!, store => store.TurnOffAsync(reader.UserId, Ct));
                await StoreAsync(harness!, store => store.TurnOnAsync(reader.UserId, Ct));
            },
        }]);
        using var _ = harness;

        for (var h = 0; h < 6 * 24; h++)
        {
            await RunAsync(harness);
            await SaveFormAsync(reader, harness, (short)((h % 7) + 1), h % 24);
            harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal("Mon 21 Failed 3", await BooksAsync(reader));
        Assert.Single(harness.Handler.Requests);
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task The_sixth_start_in_a_day_sends_no_request(int starts, bool written)
    {
        var reader = await ReaderAsync();
        DateTimeOffset[] earlier = [Now.AddHours(-25), .. Enumerable.Range(1, starts).Select(i => Now.AddHours(-i))];
        await reader.Reader.SqlAsync($"UPDATE book_settings SET run_starts = {earlier} WHERE user_id = {reader.UserId}");
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);

        Assert.Equal(written ? 5 : 0, harness.Handler.Requests.Count);
        Assert.Equal(written ? "Mon 21 Ready 1" : "Mon 21 Failed 1", await BooksAsync(reader));
        Assert.Equal(5, (await reader.SettingsAsync())!.RunStarts.Count(t => t > Now.AddDays(-1)));
    }

    [Fact]
    public async Task Old_pieces_without_a_text_keep_no_newer_one_out_and_thirty_are_the_most()
    {
        var reader = await ReaderAsync();
        for (var i = 0; i < 31; i++)
        {
            await reader.SaveAsync($"pointer {i}", Now.AddDays(-10));
        }

        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = 'Too short.' WHERE save_id IN (SELECT id FROM saves WHERE title LIKE 'pointer%')");
        using var harness = DigestHarness.Create(Db, Bad(1));

        await RunAsync(harness);

        Assert.All(["canary one", "canary two", "canary three"], t => Assert.Contains(t, harness.UserMessage(0), StringComparison.Ordinal));
        Assert.Equal(30, harness.UserMessage(0).Split("\"number\":").Length - 1);
    }

    [Fact]
    public async Task A_chapter_of_long_articles_in_another_script_is_sent_with_shorter_texts()
    {
        var reader = await ReaderAsync();
        for (var i = 0; i < 15; i++)
        {
            await SaveAsync(reader, $"canary more {i}", -1);
        }

        var persian = string.Concat(Enumerable.Repeat("این یک متن بلند است و ادامه دارد. ", 1500));
        await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {persian} WHERE save_id IN (SELECT id FROM saves)");
        var all = Enumerable.Range(1, 18).ToArray();
        using var harness = DigestHarness.Create(Db, [
            DigestHarness.Answer(JsonSerializer.Serialize(new { title = "T", opening = "O", chapters = new[] { new { title = "A", pieces = all } } })), .. Checked(1, 2)]);

        await RunAsync(harness);

        Assert.Equal("Mon 21 Ready 1", await BooksAsync(reader));
        Assert.InRange(PromptText.WireLength(harness.UserMessage(1)), 300_000, 520_000);
    }

    [Fact]
    public async Task A_reader_who_moved_west_gets_the_book_at_their_own_time()
    {
        var reader = await ReaderAsync();
        await reader.Reader.SqlAsync($"UPDATE schedules SET time_zone = 'America/New_York'");
        using var harness = DigestHarness.Create(Db, Whole());

        await RunAsync(harness);
        Assert.Empty(harness.Handler.Requests);
        Assert.Equal((null, Now.AddHours(6)), ((await reader.SettingsAsync())!.LastSkippedAt, (await reader.SettingsAsync())!.NextAt!.Value));

        harness.Clock.SetUtcNow(Now.AddHours(6));
        await RunAsync(harness);
        Assert.Equal("Mon 21 Ready 1", await BooksAsync(reader));
    }

    [Fact]
    public async Task A_claim_lost_before_the_start_makes_no_call()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, Whole());
        var lease = Now.AddMinutes(30);
        await reader.Reader.SqlAsync($"UPDATE book_settings SET locked_until = {lease} WHERE user_id = {reader.UserId}");
        await using var other = Db.NewContext();
        await using var transaction = await other.Database.BeginTransactionAsync(Ct);
        await other.Database.ExecuteSqlAsync($"UPDATE book_settings SET locked_until = {lease.AddMinutes(1)} WHERE user_id = {reader.UserId}", Ct);

        // The run reads its claim, then waits for the row that another worker is taking.
        await using var scope = harness.Services.CreateAsyncScope();
        var run = scope.ServiceProvider.GetRequiredService<BookRun>().RunAsync(new WorkClaim(reader.UserId, lease), Ct);
        await using var watch = Db.NewContext();
        while (!run.IsCompleted && await watch.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync(Ct) == 0)
        {
            await Task.Delay(20, Ct);
        }

        Assert.False(run.IsCompleted);
        await transaction.CommitAsync(Ct);
        await run;

        Assert.Empty(harness.Handler.Requests);
        Assert.Equal("", await BooksAsync(reader));
    }

    [Fact]
    public async Task With_the_feature_off_the_digest_host_writes_no_book()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [], new Dictionary<string, string?> { ["Books:Enabled"] = "false" });

        Assert.Empty(harness.Services.GetServices<IHostedService>().OfType<BookWorker>());
        Assert.Null(harness.Services.GetService<BookRun>());
        Assert.Equal(Now, (await reader.SettingsAsync())!.NextAt);
    }

    [Fact]
    public async Task A_refused_key_is_still_the_reason_the_next_morning()
    {
        var reader = await ReaderAsync();
        using var harness = DigestHarness.Create(Db, [StubStep.Respond("error-invalid-key")]);
        await RunAsync(harness);
        harness.Clock.SetUtcNow(Now.AddDays(1));

        await RunAsync(harness);

        Assert.Equal((2, AiErrorKinds.KeyInvalid), ((await BookAsync(reader)).Attempts, (await BookAsync(reader)).Problem));
        Assert.Single(harness.Handler.Requests);
    }
}
