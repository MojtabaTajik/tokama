using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Books;

/// <summary>What the next book is written from, against a real database.</summary>
public sealed class BookPiecesTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => BooksSeed.Now;

    // A third writer holds the row's key, so both presses find no row and both write it.
    [Fact]
    public async Task Two_take_outs_of_one_piece_at_once_leave_one_row()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var saveId = await reader.SaveAsync("the save");

        var taken = await BothBehindAsync(
            holder => holder.BookExclusions.Add(new BookExclusion { Kind = BookPieceKind.Save, SourceId = saveId }),
            store => store.TakeOutAsync(BookPieceKind.Save, saveId, Ct));

        Assert.Equal([true, true], taken);
        Assert.Single(await reader.ExclusionsAsync());
    }

    [Fact]
    public async Task Two_presses_of_turn_on_at_once_make_one_row()
    {
        var reader = await BooksSeed.CreateAsync(db);

        await BothBehindAsync(
            holder => holder.BookSettings.Add(new BookSettings { DayOfWeek = 1, Minimum = 5 }),
            async store =>
            {
                await store.TurnOnAsync(Ct);
                return true;
            });

        var row = (await reader.SettingsAsync())!;
        Assert.Equal((true, BookStore.DefaultDay, BookStore.DefaultMinimum), (row.Enabled, row.DayOfWeek, row.Minimum));
    }

    /// <summary>Runs <paramref name="work"/> twice while a row that is not committed holds its key, then drops that row.</summary>
    private async Task<bool[]> BothBehindAsync(Action<TokamaDbContext> hold, Func<BookStore, Task<bool>> work)
    {
        await using var one = db.NewContext();
        await using var two = db.NewContext();
        Task<bool> Run(TokamaDbContext context) => work(new BookStore(context, new BookPieces(context), new FakeTimeProvider(Now)));

        Task<bool>[] both;
        await using (var holder = db.NewContext())
        await using (var held = await holder.Database.BeginTransactionAsync(Ct))
        {
            hold(holder);
            await holder.SaveChangesAsync(Ct);
            both = [Task.Run(() => Run(one), Ct), Task.Run(() => Run(two), Ct)];
            await db.WaitForWritersAsync(2);

            await held.RollbackAsync(Ct);
        }

        return await Task.WhenAll(both);
    }

    [Fact]
    public async Task A_piece_is_a_save_with_text_or_a_pick_marked_worth_it_for_28_days_that_no_book_has()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var edge = Now - TimeSpan.FromDays(28);

        await reader.SaveAsync("save", Now.AddDays(-2), "https://site.example/save");
        await reader.SaveAsync("video", Now.AddDays(-3), kind: SaveKind.Video);
        await reader.SaveAsync("archived", Now.AddDays(-4), archived: true);
        await reader.SaveAsync("save on the last day", edge);
        await reader.SaveAsync("save one second too old", edge.AddSeconds(-1));
        await reader.SaveAsync("save without text", text: false);
        await reader.UsedAsync(BookPieceKind.Save, await reader.SaveAsync("save in a book"));
        await reader.ExcludeAsync(BookPieceKind.Save, await reader.SaveAsync("save taken out"));

        await reader.PickAsync("pick", Now.AddDays(-1));
        await reader.PickAsync("pick on the last day", edge);
        await reader.PickAsync("pick one second too old", edge.AddSeconds(-1));
        await reader.PickAsync("pick not interested", rating: PickRating.NotInterested);
        await reader.PickAsync("pick not rated", rating: null);
        await reader.PickAsync("pick without an item", item: false);
        await reader.UsedAsync(BookPieceKind.Pick, await reader.PickAsync("pick in a book"));
        await reader.ExcludeAsync(BookPieceKind.Pick, await reader.PickAsync("pick taken out"));

        var pieces = await ListAsync(reader);

        Assert.Equal(
            ["save on the last day", "pick on the last day", "video", "save", "pick"],
            pieces.Select(p => p.Title));
        var save = Assert.Single(pieces, p => p.Title == "save");
        Assert.Equal((BookPieceKind.Save, "site.example", SaveKind.Page, 7, 14, true),
            (save.Kind, save.Site, save.Medium, save.Minutes, save.Characters, save.IsPointer));
        Assert.Equal(SaveKind.Video, Assert.Single(pieces, p => p.Title == "video").Medium);
        var pick = Assert.Single(pieces, p => p.Title == "pick");
        Assert.Equal((BookPieceKind.Pick, "The Warm House", 1, 4, Now.AddDays(27)),
            (pick.Kind, pick.Site, pick.Minutes, pick.Characters, pick.LeavesAt));
    }

    [Fact]
    public async Task The_same_address_counts_once_and_stays_out_after_the_save_was_taken_out_and_deleted()
    {
        const string url = "https://site.example/twice";
        var reader = await BooksSeed.CreateAsync(db);
        var saveId = await reader.SaveAsync("the save", url: url);
        var pickId = await reader.PickAsync("the pick", url: url);
        Assert.Equal(["the save"], (await ListAsync(reader)).Select(p => p.Title));

        await using (var context = db.NewContext())
        {
            var store = new BookStore(context, new BookPieces(context), new FakeTimeProvider(Now));
            Assert.True(await store.TakeOutAsync(BookPieceKind.Save, saveId, Ct));
        }

        Assert.Empty(await ListAsync(reader));
        Assert.Equal(
            new[] { (BookPieceKind.Pick, pickId), (BookPieceKind.Save, saveId) }.OrderBy(x => x.Item2),
            (await reader.ExclusionsAsync()).Select(x => (x.Kind, x.SourceId)));

        await reader.Reader.SqlAsync($"DELETE FROM saves WHERE id = {saveId}");
        Assert.Empty(await ListAsync(reader));
    }

    // An episode's own address is its sound's: its page is what the pick shares with it.
    [Theory]
    [InlineData("taken out")]
    [InlineData("used by a book")]
    public async Task The_pick_of_an_episodes_page_stays_out_after_the_episode_is_deleted(string how)
    {
        const string url = "https://site.example/show";
        var reader = await BooksSeed.CreateAsync(db);
        var saveId = await reader.SaveAsync("the episode", url: "https://sound.example/1.mp3", kind: SaveKind.Episode);
        await reader.Reader.SqlAsync($"UPDATE saves SET url = {url} WHERE id = {saveId}");
        await reader.PickAsync("the show notes", url: url);

        await using (var context = db.NewContext())
        {
            var store = new BookStore(context, new BookPieces(context), new FakeTimeProvider(Now));
            if (how == "taken out")
            {
                Assert.True(await store.TakeOutAsync(BookPieceKind.Save, saveId, Ct));
            }
            else
            {
                // As the writer does for the pieces of a ready book.
                await reader.UsedAsync(BookPieceKind.Save, saveId);
                await store.ExcludePicksOfSavesAsync([saveId], Ct);
            }
        }

        await reader.Reader.SqlAsync($"DELETE FROM saves WHERE id = {saveId}");

        Assert.Empty(await ListAsync(reader));
    }

    [Fact]
    public async Task A_save_taken_out_leaves_the_pick_of_another_saved_address()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var saveId = await reader.SaveAsync("the save", url: "https://site.example/this");
        var pickId = await reader.PickAsync("its pick", url: "https://site.example/this");
        await reader.SaveAsync("another save", url: "https://site.example/that");
        await reader.PickAsync("another pick", url: "https://site.example/that");

        await using (var context = db.NewContext())
        {
            var store = new BookStore(context, new BookPieces(context), new FakeTimeProvider(Now));
            Assert.True(await store.TakeOutAsync(BookPieceKind.Save, saveId, Ct));
        }

        Assert.Equal(
            new[] { (BookPieceKind.Pick, pickId), (BookPieceKind.Save, saveId) }.OrderBy(x => x.Item2),
            (await reader.ExclusionsAsync()).Select(x => (x.Kind, x.SourceId)));
    }

    [Fact]
    public async Task A_save_whose_text_is_gone_leaves_the_pick_of_its_address_and_two_picks_count_once()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await reader.SaveAsync("save without text", url: "https://site.example/b", text: false);
        await reader.PickAsync("its pick", url: "https://site.example/b");
        await reader.PickAsync("marked second", Now.AddDays(-1), "https://site.example/c");

        // A second item with the same address, as a second feed gives it.
        await reader.PickAsync("marked first", Now.AddDays(-2), "https://site.example/c");

        Assert.Equal(["marked first", "its pick"], (await ListAsync(reader)).Select(p => p.Title));
    }

    [Fact]
    public async Task A_pick_taken_out_takes_the_readers_other_picks_of_its_address_with_it()
    {
        const string url = "https://site.example/marked-twice";
        var reader = await BooksSeed.CreateAsync(db);
        var first = await reader.PickAsync("marked first", Now.AddDays(-2), url);
        var second = await reader.PickAsync("marked second", Now.AddDays(-1), url);
        await reader.PickAsync("another address", url: "https://site.example/other");

        await using (var context = db.NewContext())
        {
            var store = new BookStore(context, new BookPieces(context), new FakeTimeProvider(Now));
            Assert.True(await store.TakeOutAsync(BookPieceKind.Pick, first, Ct));
        }

        Assert.Equal(["another address"], (await ListAsync(reader)).Select(p => p.Title));
        Assert.Equal([first, second], (await reader.ExclusionsAsync()).Select(x => x.SourceId));
    }

    [Fact]
    public async Task A_used_or_taken_out_address_stays_out_when_it_is_picked_again_or_saved_later()
    {
        const string used = "https://site.example/used";
        const string takenOut = "https://site.example/taken-out";
        var reader = await BooksSeed.CreateAsync(db);
        await reader.UsedAsync(BookPieceKind.Pick, await reader.PickAsync("used", Now.AddDays(-3), used));
        await reader.ExcludeAsync(BookPieceKind.Pick, await reader.PickAsync("taken out", Now.AddDays(-3), takenOut));

        await reader.PickAsync("used, picked again", url: used);
        await reader.PickAsync("taken out, picked again", url: takenOut);
        Assert.Empty(await ListAsync(reader));

        await reader.SaveAsync("saved later", url: used);
        await reader.SaveAsync("saved later too", url: takenOut);
        Assert.Empty(await ListAsync(reader));
    }

    [Fact]
    public async Task The_address_of_a_used_save_stays_out_after_its_text_is_gone()
    {
        const string url = "https://site.example/used-save";
        var reader = await BooksSeed.CreateAsync(db);
        await reader.UsedAsync(BookPieceKind.Save, await reader.SaveAsync("used save", Now.AddDays(-31), url, text: false));
        await reader.PickAsync("its address, picked later", url: url);

        Assert.Empty(await ListAsync(reader));
    }

    [Fact]
    public async Task Take_out_writes_all_its_rows_or_none()
    {
        const string url = "https://site.example/half";
        var reader = await BooksSeed.CreateAsync(db);
        var saveId = await reader.SaveAsync("the save", url: url);
        await reader.PickAsync("the pick", url: url);

        // The second insert, the one for the pick, fails.
        var fault = new DbFault("book_exclusions", () => DbFaults.Refused(), nth: 2);
        await using var context = new TokamaDbContext(
            new DbContextOptionsBuilder<TokamaDbContext>(TestDb.Options(db.ConnectionString)).AddInterceptors(fault).Options);
        var store = new BookStore(context, new BookPieces(context), new FakeTimeProvider(Now));

        await Assert.ThrowsAnyAsync<DbException>(() => store.TakeOutAsync(BookPieceKind.Save, saveId, Ct));

        Assert.True(fault.Happened);
        Assert.Empty(await reader.ExclusionsAsync());
    }

    [Fact]
    public async Task An_archived_save_is_no_piece_until_it_is_moved_back_and_the_next_book_counts_without_it()
    {
        var reader = await BooksSeed.CreateAsync(db);
        await reader.SaveAsync("kept", Now.AddDays(-2));
        var archived = await reader.SaveAsync("archived", Now.AddDays(-1), archived: true);

        Assert.Equal(["kept"], (await ListAsync(reader)).Select(p => p.Title));
        Assert.Equal((1, 1), await NextAsync());

        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = NULL WHERE id = {archived}");

        Assert.Equal(["kept", "archived"], (await ListAsync(reader)).Select(p => p.Title));
        Assert.Equal((2, 2), await NextAsync());

        async Task<(int All, int Counted)> NextAsync()
        {
            await using var context = db.NewContext();
            var next = await new BookPieces(context).NextAsync(5, Now.AddDays(3), Now, Ct);
            return (next.All.Count, next.Counted.Count);
        }
    }

    [Fact]
    public async Task A_book_leaves_out_a_save_archived_before_its_first_try_and_keeps_one_archived_later()
    {
        var reader = await BooksSeed.CreateAsync(db);
        var due = Now.AddHours(-3);
        var before = await reader.SaveAsync("archived before the first try", Now.AddDays(-2));
        var after = await reader.SaveAsync("archived after it", Now.AddDays(-1));
        // The book time passed, and the run came an hour ago.
        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = {Now.AddHours(-2)} WHERE id = {before}");
        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = {Now} WHERE id = {after}");

        await using var context = db.NewContext();
        var pieces = await new BookPieces(context).OfBookAsync(new Book { DueAt = due, CreatedAt = Now.AddHours(-1) }, 1, Ct);

        Assert.Equal(["archived after it"], pieces.Select(p => p.Title));
    }

    // An episode is stored under its sound's address, and stands for its page as a save of it does.
    [Fact]
    public async Task A_pick_of_a_page_with_a_saved_episode_is_no_second_piece_and_two_episodes_are_two()
    {
        const string url = "https://site.example/show";
        var reader = await BooksSeed.CreateAsync(db);
        var first = await reader.SaveAsync("first episode", url: "https://sound.example/1.mp3", kind: SaveKind.Episode);
        var second = await reader.SaveAsync("second episode", url: "https://sound.example/2.mp3", kind: SaveKind.Episode);
        await reader.Reader.SqlAsync($"UPDATE saves SET url = {url} WHERE id IN ({first}, {second})");
        var pick = await reader.PickAsync("the show notes", url: url);
        var filler = await reader.FillerAsync("fills a thin week", url: url);

        await using var context = db.NewContext();
        var pieces = new BookPieces(context);

        Assert.Equal(["first episode", "second episode"], (await ListAsync(reader)).Select(p => p.Title).Order());
        Assert.Equal(0, (await pieces.NextAsync(3, Now.AddDays(3), Now, Ct)).Picks);

        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = {Now.AddHours(-1)}");

        Assert.Empty(await pieces.ListAsync(Now, Ct));
        Assert.Empty(await pieces.PicksThatCanJoinAsync([pick, filler], Ct));
    }

    [Fact]
    public async Task A_pick_with_the_address_of_an_archived_save_stays_out()
    {
        const string url = "https://site.example/archived";
        const string linkOnly = "https://site.example/link-only";
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("the save", url: url, archived: true);
        var worthIt = await reader.PickAsync("worth it", url: url);
        var filler = await reader.FillerAsync("fills a thin week", url: url);
        var noText = await reader.PickAsync("saved as a link", url: linkOnly);
        var link = await reader.SaveAsync("link only", url: linkOnly, text: false, archived: true);
        await reader.SaveAsync("own one");
        await reader.SaveAsync("own two");

        await using var context = db.NewContext();
        var pieces = new BookPieces(context);
        async Task<long[]> JoinAsync() => [.. (await pieces.PicksThatCanJoinAsync([worthIt, filler, noText], Ct)).Order()];

        Assert.Equal(["own one", "own two"], (await ListAsync(reader)).Select(p => p.Title).Order());
        Assert.Equal(0, (await pieces.NextAsync(3, Now.AddDays(3), Now, Ct)).Picks);
        Assert.Empty(await JoinAsync());

        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = NULL WHERE id = {save}");

        Assert.Equal(new[] { worthIt, filler }.Order(), await JoinAsync());

        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = NULL WHERE id = {link}");

        Assert.Equal(new[] { worthIt, filler, noText }.Order(), await JoinAsync());
    }

    [Fact]
    public async Task An_archived_save_keeps_its_page_out_also_when_it_has_grown_old()
    {
        const string url = "https://site.example/aged";
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("the save", Now.AddDays(-26), url, archived: true);
        await reader.PickAsync("the pick", Now.AddDays(-15), url);
        await using var context = db.NewContext();
        var pieces = new BookPieces(context);

        Assert.Empty(await pieces.ListAsync(Now, Ct));
        // The save is now older than a piece can be.
        Assert.Empty(await pieces.ListAsync(Now.AddDays(3), Ct));

        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = NULL WHERE id = {save}");

        Assert.Equal(["the pick"], (await pieces.ListAsync(Now.AddDays(3), Ct)).Select(p => p.Title));
    }

    [Theory]
    [InlineData(-2, 0)]
    [InlineData(0, 1)]
    public async Task A_book_already_being_made_keeps_the_pick_of_a_save_archived_later(int archivedHours, int pieces)
    {
        const string url = "https://site.example/link";
        var reader = await BooksSeed.CreateAsync(db);
        var save = await reader.SaveAsync("link only", Now.AddDays(-2), url, text: false);
        await reader.PickAsync("the pick", Now.AddDays(-1), url);
        await reader.Reader.SqlAsync($"UPDATE saves SET archived_at = {Now.AddHours(archivedHours)} WHERE id = {save}");
        await using var context = db.NewContext();

        var book = new Book { DueAt = Now.AddHours(-3), CreatedAt = Now.AddHours(-1) };

        Assert.Equal(pieces, (await new BookPieces(context).OfBookAsync(book, 1, Ct)).Count);
    }

    private async Task<List<BookPiece>> ListAsync(BooksSeed reader)
    {
        await using var context = db.NewContext();
        return await new BookPieces(context).ListAsync(Now, Ct);
    }
}
