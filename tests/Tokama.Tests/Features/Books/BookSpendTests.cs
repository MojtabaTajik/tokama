using Microsoft.EntityFrameworkCore;
using Tokama.Features.Books;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Books;

/// <summary>What books cost, on <c>/settings/api-key</c>, and the notice after a book was stopped, through the real web host.</summary>
public sealed class BookSpendTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<BooksSeed> ReaderAsync(params (BookStatus Status, DateTimeOffset Created, decimal Cost)[] books)
    {
        var reader = await BooksSeed.CreateAsync(db);
        await reader.Reader.KeyAsync();
        await using var context = db.NewContext();
        context.Books.AddRange(books.Select(b => new Book
        {
            Status = b.Status,
            CreatedAt = b.Created,
            CostUsd = b.Cost,
            DueAt = b.Created,
            BookDate = DateOnly.FromDateTime(b.Created.UtcDateTime),
        }));
        await context.SaveChangesAsync(Ct);
        return reader;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_page_sums_every_book_of_the_reader_while_books_is_on(bool on)
    {
        var now = BooksSeed.Now;
        var reader = await ReaderAsync(
            (BookStatus.Ready, now, 0.40m), (BookStatus.Failed, now.AddDays(-1), 0.05m), (BookStatus.Ready, now.AddMonths(-1), 0.30m),
            (BookStatus.Ready, now.AddMonths(-2), 9m));
        // The working card, which holds the spend lines, is for a key whose model is still enabled.
        await reader.Reader.SqlAsync($"UPDATE api_keys SET model = 'claude-sonnet-5-6'");
        await using var factory = new TokamaWebFactory(
            db.ConnectionString, new Dictionary<string, string?> { ["Books:Enabled"] = on ? "true" : "false" }, clockStart: now);
        using var client = factory.CreateSignedInClient();

        var page = await client.GetStringAsync("/settings/api-key", Ct);

        Assert.Equal(on, page.Contains("<li>Books cost about $0.45 so far in December, and $0.30 in November.</li>", StringComparison.Ordinal));
        Assert.Equal(on, page.Contains("Books cost", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "Your first book cost about $0.90 on your API key. That is about $4 a month.")]
    [InlineData(2, "Your last 2 books cost about $0.60 each on your API key. That is about $3 a month.")]
    [InlineData(4, "Your last 3 books cost about $0.40 each on your API key. That is about $2 a month.")]
    public async Task The_settings_page_says_what_the_newest_ready_books_cost(int books, string? sentence)
    {
        var now = BooksSeed.Now;
        decimal[] costs = books switch { 1 => [0.90m], 2 => [0.30m, 0.90m], 4 => [9m, 0.20m, 0.30m, 0.70m], _ => [] };
        var reader = await ReaderAsync(
            [.. costs.Select((c, i) => (BookStatus.Ready, now.AddDays(i - 10), c)), (BookStatus.Failed, now, 8m)]);
        await reader.Reader.SqlAsync($"UPDATE api_keys SET model = 'claude-sonnet-5-6'");
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: now);
        using var client = factory.CreateSignedInClient();

        var page = await client.GetStringAsync("/settings/schedule", Ct);

        Assert.Equal(sentence is null, page.Contains("A book costs an estimated", StringComparison.Ordinal));
        Assert.Equal(sentence is null, page.Contains("After your first book this page shows what yours cost.", StringComparison.Ordinal));
        if (sentence is not null)
        {
            Assert.Contains(sentence, page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_estimate_before_the_first_book_counts_the_readers_list()
    {
        var now = BooksSeed.Now;
        var reader = await ReaderAsync([]);
        await reader.Reader.SqlAsync($"UPDATE api_keys SET model = 'claude-sonnet-5-6'");
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: now);
        using var client = factory.CreateSignedInClient();
        async Task<string> SentenceAsync()
        {
            var page = await client.GetStringAsync("/settings/schedule", Ct);
            var start = page.IndexOf("A book costs an estimated", StringComparison.Ordinal);
            return page[start..page.IndexOf("API key.", start, StringComparison.Ordinal)];
        }

        var without = await SentenceAsync();
        await using (var context = db.NewContext())
        {
            context.Interests.Add(new Interest { Text = new string('p', 20_000), SavedAt = now });
            await context.SaveChangesAsync(Ct);
        }

        Assert.NotEqual(without, await SentenceAsync());
    }

    [Fact]
    public async Task Turning_the_book_off_while_it_is_written_is_said_once()
    {
        const string notice = "The book that was being written was stopped";
        var reader = await ReaderAsync((BookStatus.Writing, BooksSeed.Now, 0.10m));
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: BooksSeed.Now);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, ("on", "1"));

        Assert.Contains(notice, await PostAsync(client, ("off", "1")), StringComparison.Ordinal);
        Assert.DoesNotContain(notice, await client.GetStringAsync("/settings/schedule", Ct), StringComparison.Ordinal);

        // Turned on again, the next run is the next book day, and the stopped book is not taken up.
        await PostAsync(client, ("on", "1"));
        Assert.True((await reader.SettingsAsync())!.NextAt > BooksSeed.Now.AddDays(1));
        await using var context = db.NewContext();
        var book = await context.Books.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((BookStatus.Failed, BookStore.Stopped, (short)3), (book.Status, book.Problem, book.Attempts));
        Assert.DoesNotContain(notice, await PostAsync(client, ("off", "1")), StringComparison.Ordinal);
    }

    private static async Task<string> PostAsync(HttpClient client, (string Name, string Value) field)
    {
        var html = await client.GetStringAsync("/settings/schedule", Ct);
        using var response = await SignInTestClient.PostFormAsync(client, "/settings/book", html, field);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Ct);
    }
}
