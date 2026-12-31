using System.Net;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary><c>/saved</c> and <c>/saved/archive</c>.</summary>
public sealed class SavedPageTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly DateTimeOffset _at = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_list_shows_the_saves_and_takes_no_markup_from_them()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        await SavesPageKit.SeedAsync(db, "Oldest", _at, "https://maps.example/loop", text: false);
        await SavesPageKit.SeedAsync(db, "<script>alert(1)</script>", _at.AddHours(1), "javascript:alert(2)");
        await SavesPageKit.SeedAsync(db, "A video", _at.AddHours(2), "https://video.example/1", kind: SaveKind.Video);
        await SavesPageKit.SeedAsync(db, "Put away", _at.AddHours(3), archived: true);

        var html = await SavesPageKit.GetAsync(session, "/saved");

        Assert.Equal(["A video", "&lt;script&gt;alert(1)&lt;/script&gt;", "Oldest"], SavesPageKit.Titles(html));
        Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"javascript:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("the saved text", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://maps.example/loop\" target=\"_blank\" rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
        Assert.Contains("7 min video", html, StringComparison.Ordinal);
        Assert.DoesNotContain("0 min", html, StringComparison.Ordinal);
        Assert.Single(html.Split("Link only: there is no text to summarize").Skip(1));
    }

    [Fact]
    public async Task A_save_is_archived_moved_back_and_deleted_with_its_text()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        var id = await SavesPageKit.SeedAsync(db, "Mine", _at);
        var form = ("saveId", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        async Task<DateTimeOffset?> ArchivedAtAsync()
        {
            await using var read = db.NewContext();
            return await read.Saves.Where(s => s.Id == id).Select(s => s.ArchivedAt).SingleAsync(Ct);
        }

        var open = await SavesPageKit.GetAsync(session, "/saved");
        using (var archived = await SignInTestClient.PostFormAsync(session, "/saved?handler=archive", open, form))
        {
            Assert.Equal("/saved", archived.Headers.Location!.OriginalString);
        }

        // A second press on a page that is out of date keeps the first time.
        var first = await ArchivedAtAsync();
        h.Factory.Clock.Advance(TimeSpan.FromHours(1));
        using (await SignInTestClient.PostFormAsync(session, "/saved?handler=archive", open, form))
        {
        }

        Assert.NotNull(first);
        Assert.Equal(first, await ArchivedAtAsync());

        // Everything archived is not "nothing saved": the way to the archive stays.
        var empty = await SavesPageKit.GetAsync(session, "/saved");
        Assert.Empty(SavesPageKit.Titles(empty));
        Assert.Contains("href=\"/saved/archive\"", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing saved yet", empty, StringComparison.Ordinal);
        Assert.Contains("Everything is archived", empty, StringComparison.Ordinal);

        var archive = await SavesPageKit.GetAsync(session, "/saved/archive");
        Assert.Equal(["Mine"], SavesPageKit.Titles(archive));
        using (await SignInTestClient.PostFormAsync(session, "/saved/archive?handler=moveback", archive, form))
        {
        }

        Assert.Equal(["Mine"], SavesPageKit.Titles(await SavesPageKit.GetAsync(session, "/saved")));

        // An archive tab left open cannot delete a save that was moved back.
        using (var stale = await SignInTestClient.PostFormAsync(session, "/saved/archive?handler=delete", archive, form))
        {
            Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
        }

        var saved = await SavesPageKit.GetAsync(session, "/saved");
        Assert.Equal(["Mine"], SavesPageKit.Titles(saved));
        using (await SignInTestClient.PostFormAsync(session, "/saved?handler=archive", saved, form))
        {
        }

        using (await SignInTestClient.PostFormAsync(session, "/saved/archive?handler=delete", archive, form))
        {
        }

        await using var context = db.NewContext();
        Assert.False(await context.Saves.AnyAsync(s => s.Id == id, Ct));
        Assert.False(await context.SaveTexts.AnyAsync(t => t.SaveId == id, Ct));
        Assert.Contains("Nothing saved yet", await SavesPageKit.GetAsync(session, "/saved"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fifty_saves_are_a_page_and_a_button_leads_back_to_the_page_it_was_on()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        var oldest = await SavesPageKit.SeedAsync(db, "Save 0", _at);
        for (var i = 1; i < 50; i++)
        {
            await SavesPageKit.SeedAsync(db, $"Save {i}", _at.AddMinutes(i));
        }

        // Exactly one page: nothing leads to an empty second one.
        Assert.DoesNotContain(">Older", await SavesPageKit.GetAsync(session, "/saved"), StringComparison.Ordinal);
        for (var i = 50; i <= 51; i++)
        {
            await SavesPageKit.SeedAsync(db, $"Save {i}", _at.AddMinutes(i));
        }

        var first = await SavesPageKit.GetAsync(session, "/saved");
        var second = await SavesPageKit.GetAsync(session, "/saved?page=2");

        Assert.Equal(50, SavesPageKit.Titles(first).Length);
        Assert.Contains("href=\"/saved?page=2\">Older", first, StringComparison.Ordinal);
        Assert.Equal(["Save 1", "Save 0"], SavesPageKit.Titles(second));
        Assert.Contains("href=\"/saved\">Newer", second, StringComparison.Ordinal);
        Assert.Equal(SavesPageKit.Titles(second), SavesPageKit.Titles(await SavesPageKit.GetAsync(session, "/saved?page=999")));

        using var archived = await SignInTestClient.PostFormAsync(
            session, "/saved?handler=archive", second,
            ("saveId", oldest.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("from", "2"));

        Assert.Equal("/saved?page=2", archived.Headers.Location!.OriginalString);
        Assert.Equal(["Save 1"], SavesPageKit.Titles(await SavesPageKit.GetAsync(session, "/saved?page=2")));
    }
}
