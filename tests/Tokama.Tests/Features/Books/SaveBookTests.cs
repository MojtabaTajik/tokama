using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tokama.Features.Books;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Books;

/// <summary>
/// What a save's card says of its book, and the way from there to the book. The clock is Monday 2026-12-21 12:00 UTC.
/// </summary>
public sealed class SaveBookTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private static readonly DateOnly _thisYear = new(2026, 12, 20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BookBlock Text(params int[] sources) => new(Text: "What the pages say.", Sources: sources);

    private static BookBlock Quote(int source) => new(Quote: "in their own words", Source: source);

    /// <summary>A book of these saves, numbered in this order; <paramref name="full"/> names the numbers it lists.</summary>
    private async Task<long> BookAsync(
        DateOnly date, long[] saves, BookBlock[]? blocks = null, int[]? full = null, BookStatus status = BookStatus.Ready,
        string? content = null)
    {
        await using var context = db.NewContext();
        var book = new Book
        {
            Status = status,
            BookDate = date,
            CreatedAt = BooksSeed.Now,
            ReadyAt = BooksSeed.Now,
            Title = $"Book of {date:yyyy-MM-dd}",
            Content = content ?? new BookContent([new(
                "A chapter", 10, blocks ?? [Text([.. Enumerable.Range(1, saves.Length)])],
                [.. (full ?? []).Select(n => new BookFurther(n, "More there."))])]).ToJson(),
        };
        context.Books.Add(book);
        await context.SaveChangesAsync(Ct);
        context.BookSources.AddRange(saves.Select((id, i) => new BookSource
        {
            BookId = book.Id,
            Number = (short)(i + 1),
            Kind = BookPieceKind.Save,
            SourceId = id,
            Title = "A source",
        }));
        await context.SaveChangesAsync(Ct);
        return book.Id;
    }

    /// <summary>Each card of a list: its title, and what it says of a book, or nothing.</summary>
    private static async Task<Dictionary<string, string>> NotesAsync(HttpClient client, string list)
    {
        var page = await TodayPage.GetAsync(client, list);
        return page.Document.QuerySelectorAll(".saves__item").ToDictionary(
            card => card.QuerySelector(".saves__title")!.TextContent.Trim(),
            card => card.QuerySelector(".saves__meta > a.saves__book:last-child")?.TextContent.Trim() ?? "");
    }

    [Fact]
    public async Task A_card_in_both_lists_names_its_book_and_says_when_the_book_only_listed_the_page()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var cited = await reader.SaveAsync("cited");
        var quoted = await reader.SaveAsync("quoted");
        var listed = await reader.SaveAsync("listed");
        var both = await reader.SaveAsync("cited and listed");
        var archived = await reader.SaveAsync("archived", archived: true);
        var older = await reader.SaveAsync("last year", archived: true);
        var writing = await reader.SaveAsync("book being made");
        var failed = await reader.SaveAsync("book that failed");
        var unused = await reader.SaveAsync("unused");
        var book = await BookAsync(
            _thisYear, [cited, quoted, listed, both, archived], [Text(1, 5), Quote(2), Text(4)], full: [3, 4]);
        await BookAsync(new DateOnly(2025, 12, 28), [older]);
        await BookAsync(_thisYear.AddDays(7), [writing], status: BookStatus.Writing);
        await BookAsync(_thisYear.AddDays(14), [failed], status: BookStatus.Failed);
        // A pick with the same id as a save says nothing of the save, also in a book that has saves.
        await using (var context = db.NewContext())
        {
            context.BookSources.Add(new BookSource { BookId = book, Number = 6, Kind = BookPieceKind.Pick, SourceId = unused });
            await context.SaveChangesAsync(Ct);
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var saved = await NotesAsync(client, "/saved");
        var archive = await NotesAsync(client, "/saved/archive");

        Assert.Equal("In your book of 20 December", saved["cited"]);
        Assert.Equal("In your book of 20 December", saved["quoted"]);
        Assert.Equal("Only listed in your book of 20 December", saved["listed"]);
        Assert.Equal("In your book of 20 December", saved["cited and listed"]);
        Assert.Equal(["", "", ""], [saved["book being made"], saved["book that failed"], saved["unused"]]);
        Assert.Equal("In your book of 20 December", archive["archived"]);
        Assert.Equal("In your book of 28 December 2025", archive["last year"]);
        var page = await TodayPage.GetAsync(client, "/saved");
        Assert.Equal($"/saved/books?book={book}#book-{book}", page.Document.QuerySelector("a.saves__book")!.GetAttribute("href"));
    }

    [Fact]
    public async Task The_year_is_the_one_in_the_readers_zone_and_a_damaged_book_gets_the_plain_words()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("cited");
        var damaged = await reader.SaveAsync("damaged");
        await BookAsync(new DateOnly(2026, 12, 27), [save]);
        await BookAsync(new DateOnly(2026, 12, 20), [damaged], content: "{");
        // Half past midnight on New Year's Day in Amsterdam, and still the old year in UTC.
        await using var factory = new TokamaWebFactory(
            db.ConnectionString, clockStart: new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero));
        using var client = factory.CreateSignedInClient();

        var saved = await NotesAsync(client, "/saved");

        Assert.Equal("In your book of 27 December 2026", saved["cited"]);
        Assert.Equal("In your book of 20 December 2026", saved["damaged"]);
    }

    [Fact]
    public async Task Deleting_the_book_takes_the_note_away_and_the_page_stays_used()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("cited");
        var book = await BookAsync(_thisYear, [save]);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        Assert.Equal("In your book of 20 December", (await NotesAsync(client, "/saved"))["cited"]);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<BookShelf>().DeleteAsync(book, Ct));
        }

        Assert.Equal("", (await NotesAsync(client, "/saved"))["cited"]);
        Assert.Equal(save, Assert.Single(await reader.ExclusionsAsync()).SourceId);
    }

    [Fact]
    public async Task The_link_finds_its_book_on_a_later_page_and_leaves_every_book_folded()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("cited");
        var old = await BookAsync(_thisYear.AddDays(-7 * 21), [save]);
        var twentieth = await BookAsync(_thisYear.AddDays(-7 * 20), [901]);
        for (var i = 19; i >= 0; i--)
        {
            await BookAsync(_thisYear.AddDays(-7 * i), [902 + i]);
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var later = await TodayPage.GetAsync(client, $"/saved/books?book={old}");
        var first = await TodayPage.GetAsync(client, $"/saved/books?book={twentieth + 1}");
        var unknown = await TodayPage.GetAsync(client, "/saved/books?book=987654");

        Assert.Equal((2, 1), (later.Count(".books__item"), later.Count($"article#book-{old}")));
        Assert.Equal((20, 0), (first.Count(".books__item"), first.Count("details[open]")));
        Assert.Equal((20, 1), (unknown.Count(".books__item"), unknown.Count("details[open]")));
    }

    [Theory]
    [InlineData(ColorScheme.Light)]
    [InlineData(ColorScheme.Dark)]
    public async Task On_a_phone_the_link_shows_its_book_outlined_and_nothing_is_too_wide(ColorScheme scheme)
    {
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("cited", url: "https://a-rather-long-host-name.of-a-made-up-site.example/page");
        var archived = await reader.SaveAsync("listed", archived: true);
        var book = await BookAsync(new DateOnly(2025, 12, 28), [save, archived], [Text(1)], full: [2]);
        for (var i = 0; i < 24; i++)
        {
            // Twenty newer ones fill the first page; the linked book is the last of the second.
            await BookAsync(_thisYear.AddDays(-7 * i), [900 + i]);
        }

        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(390, 844);
        await page.EmulateMediaAsync(new() { ColorScheme = scheme });
        await page.GotoAsync("/saved/archive");
        await Expect(page.Locator(".saves__book")).ToHaveTextAsync("Only listed in your book of 28 December 2025");
        await FitsAsync(page);

        await page.GotoAsync("/saved");
        await FitsAsync(page);
        await page.Locator(".saves__book").ClickAsync();

        var card = page.Locator($"#book-{book}");
        await Expect(card).ToBeInViewportAsync(new() { Ratio = 1 });
        await Expect(page.Locator("details[open]")).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<double>("scrollY") > 0);
        var other = page.Locator(".books__item").First;
        Assert.NotEqual(await ShadowAsync(other), await ShadowAsync(card));
        await FitsAsync(page);
    }

    private static async Task FitsAsync(IPage page) =>
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"), page.Url);

    private static Task<string> ShadowAsync(ILocator card) => card.EvaluateAsync<string>("e => getComputedStyle(e).boxShadow");
}
