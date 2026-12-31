using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tokama.Features.Books.Writing;
using Tokama.Features.Saves.DigestNote;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.Books;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Shared.Data;

/// <summary>
/// The disk fills: the database cannot grow, so a paid answer of the model cannot be stored, while small writes still
/// can. However often the worker then runs, the number of calls stays small.
/// </summary>
public sealed class FullDiskTests(DatabaseFixture databases) : DigestTestBase(databases)
{
    private const string _key = "sk-ant-api03-canary-key-000000000000000000";

    private sealed class Disk : DbConnectionInterceptor
    {
        private bool _full;

        /// <summary>
        /// Packs the file into pages of 512 bytes, so that hardly any room is left inside them, then lets it grow no more.
        /// </summary>
        public async Task FillAsync(string connectionString)
        {
            await using var connection = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(connection);
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = DELETE; PRAGMA page_size = 512; VACUUM; PRAGMA journal_mode = WAL;";
            await command.ExecuteNonQueryAsync(Ct);
            SqliteConnection.ClearPool(connection);
            _full = true;
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            // A limit below the file's size leaves it at its size: nothing more fits.
            if (_full)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA max_page_count = 1";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    [Fact]
    public async Task A_digest_that_cannot_be_stored_is_paid_for_a_few_times_at_most()
    {
        var world = await DigestWorld.CreateAsync(Db);
        // Long titles and addresses: a pick takes a copy of them, more than the room left in any page.
        foreach (var marker in new[] { "alpha", "beta" })
        {
            await world.ItemAsync(world.FeedA, marker + new string('x', 700), hoursAgo: 1);
        }
        var disk = new Disk();
        using var harness = Harness(disk, DigestAnswers.Json(DigestAnswers.Pick("1"), DigestAnswers.Pick("2")));
        await disk.FillAsync(Db.ConnectionString);

        for (var pass = 0; pass < 12; pass++)
        {
            await harness.RunAsync();
            harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        await using var context = Db.NewContext();
        var digests = await context.Digests.AsNoTracking().ToListAsync(Ct);
        Assert.Equal((DigestStatus.Failed, "internal_error"), (digests.Single().Status, digests.Single().ErrorKind));
        Assert.Equal(0, await context.Picks.CountAsync(Ct)); // the answer did not fit
        Assert.Single(harness.Handler.Requests);
    }

    [Fact]
    public async Task A_book_that_cannot_be_stored_is_paid_for_a_few_times_at_most()
    {
        var reader = await BooksSeed.CreateAsync(Db);
        await ApiKeyRows.SeedAsync(Db, _key);
        foreach (var title in new[] { "one", "two", "three" })
        {
            var id = await reader.SaveAsync(title);
            await reader.Reader.SqlAsync($"UPDATE save_texts SET text = {BooksSeed.LongText} WHERE save_id = {id}");
        }

        await using (var seed = Db.NewContext())
        {
            seed.BookSettings.Add(new BookSettings { Enabled = true, DayOfWeek = 1, LocalTime = new TimeOnly(7, 0), Minimum = 3, NextAt = DigestHarness.Now });
            await seed.SaveChangesAsync(Ct);
        }

        var disk = new Disk();
        // One whole book's answers, over and over.
        string[] book =
        [
            """{"title":"The whole book","opening":"Two chapters this week.","chapters":[{"title":"First","pieces":[1,2]},{"title":"Second","pieces":[3]}]}""",
            Chapter(1, 2), _noFlags, Chapter(3), _noFlags,
        ];
        using var harness = Harness(disk, [.. Enumerable.Repeat(book, 12).SelectMany(answers => answers)]);
        await disk.FillAsync(Db.ConnectionString);

        for (var pass = 0; pass < 12; pass++)
        {
            await harness.Services.GetServices<IHostedService>().OfType<BookWorker>().Single().RunDueAsync(Ct);
            harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        await using var context = Db.NewContext();
        var books = await context.Books.AsNoTracking().ToListAsync(Ct);
        var written = Assert.Single(books);
        Assert.Equal((BookStatus.Failed, AiErrorKinds.Abandoned, null), (written.Status, written.Problem, written.Content));
        Assert.Equal(3 * 5, harness.Handler.Requests.Count); // three tries of one book, five calls each
    }

    [Fact]
    public async Task A_note_that_cannot_be_stored_is_paid_for_a_few_times_at_most()
    {
        var world = await DigestWorld.CreateAsync(Db);
        await world.SqlAsync($"UPDATE schedules SET next_due_at = {DigestHarness.Now.AddDays(3)}");
        await world.EarlierDigestAsync(DigestHarness.Now.AddHours(-1));
        long id;
        await using (var seed = Db.NewContext())
        {
            var save = new Save { Url = "https://a.example/p", CanonicalUrl = "https://a.example/p", Title = "Pools", Kind = SaveKind.Page, ReadMinutes = 1, SavedAt = DigestHarness.Now.AddHours(-2) };
            seed.Saves.Add(save);
            await seed.SaveChangesAsync(Ct);
            seed.SaveTexts.Add(new SaveText { SaveId = save.Id, Text = "Median latency fell by half after the change. The fix was a smaller connection pool." });
            await seed.SaveChangesAsync(Ct);
            id = save.Id;
        }

        var disk = new Disk();
        using var harness = Harness(disk, JsonSerializer.Serialize(new
        {
            summary = new string('s', 250),
            points = new[] { new { point = new string('p', 100), quote = "Median latency fell by half after the change." }, new { point = new string('q', 100), quote = "The fix was a smaller connection pool." } },
            verdict = "read",
            why = new string('w', 200),
        }));
        await disk.FillAsync(Db.ConnectionString);

        for (var pass = 0; pass < 12; pass++)
        {
            await harness.Services.GetServices<IHostedService>().OfType<SaveNoteWorker>().Single().RunDueAsync(Ct);
            harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        await using var context = Db.NewContext();
        var note = await context.SaveDigestNotes.AsNoTracking().SingleOrDefaultAsync(n => n.SaveId == id, Ct);
        Assert.Equal((SaveNoteStatus.Failed, AiErrorKinds.Abandoned, (short)3), (note!.Status, note.ErrorKind, note.Attempts));
        Assert.Equal(3, harness.Handler.Requests.Count);
    }

    private const string _noFlags = """{"flags":[]}""";

    // Longer than a page, so that the finished book needs a new one. A short book could fit in the room left in its row's
    // page: it did with the shortest of the cover names, which are drawn at random.
    private static string Chapter(params int[] sources) => JsonSerializer.Serialize(new
    {
        blocks = sources.Select(n => new { text = string.Join(' ', Enumerable.Repeat("What the piece says, in other words.", 30)), sources = new[] { n } }),
        full = Array.Empty<object>(),
    });

    private DigestHarness Harness(Disk disk, params string[] answers) => DigestHarness.Create(
        Db,
        answers.Select(a => DigestHarness.Answer(a)),
        services: s => s.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(disk)));
}
