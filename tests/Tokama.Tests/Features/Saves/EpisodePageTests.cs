using System.Net;
using System.Text.RegularExpressions;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary>A saved episode on the Saved page, and the page with its transcript.</summary>
public sealed partial class EpisodePageTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _first = "Welcome back to <b>the show</b> 😀🏃.";
    private const string _second = "If you can't say a whole sentence, it isn't an easy run.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Saved_shows_the_length_where_each_quote_is_from_and_the_way_to_the_transcript()
    {
        await using var h = SaveHarness.Create(db);
        var id = await SeedAsync(h);
        await NoteAsync(id, """[{"point":"Go slow.","quote":"it isn't an easy run","at":754},{"point":"Hello.","quote":"Welcome back to"}]""");
        using var session = await SavesPageKit.ReaderAsync(h);

        var html = Text(await SavesPageKit.GetAsync(session, "/saved"));

        Assert.Contains("52 min listen", html, StringComparison.Ordinal);
        Assert.Contains("2 main points, with quotes from the transcript", html, StringComparison.Ordinal);
        Assert.Contains("From the episode’s transcript at 12:34 “it isn't an easy run”", html, StringComparison.Ordinal);
        Assert.Contains("From the episode’s transcript “Welcome back to”", html, StringComparison.Ordinal);
        Assert.Contains("Transcripts are often automatic and can contain mistakes. Read the transcript", html, StringComparison.Ordinal);
        Assert.DoesNotContain(_second, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_transcript_page_shows_each_piece_beside_its_time_as_text()
    {
        await using var h = SaveHarness.Create(db);
        var id = await SeedAsync(h, title: "Easy <script>alert(1)</script> miles", archived: true);
        using var session = await SavesPageKit.ReaderAsync(h);

        // No note, as without an API key: the card still leads there, without the caution about its quotes.
        var card = await SavesPageKit.GetAsync(session, "/saved/archive");
        Assert.Contains($"href=\"/saved/transcript/{id}\"", card, StringComparison.Ordinal);
        Assert.DoesNotContain("often automatic", card, StringComparison.Ordinal);
        var source = await SavesPageKit.GetAsync(session, $"/saved/transcript/{id}");
        var html = Text(source);

        Assert.DoesNotContain("<script>alert", source, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>the show", source, StringComparison.Ordinal);
        Assert.Contains("Archive · Transcript Easy <script>alert(1)</script> miles", html, StringComparison.Ordinal);
        Assert.Contains($"0:00 {_first} 1:02:03 {_second}", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a page")]
    [InlineData("an episode whose text is deleted")]
    [InlineData("no save")]
    public async Task There_is_no_transcript_page_for_other_things(string what)
    {
        await using var h = SaveHarness.Create(db);
        var id = what switch
        {
            "a page" => await SavesPageKit.SeedAsync(db, "A page", h.Factory.Clock.GetUtcNow()),
            "no save" => 999_999,
            _ => await SavesPageKit.SeedAsync(db, "Old", h.Factory.Clock.GetUtcNow(), text: false, kind: SaveKind.Episode),
        };
        using var session = await SavesPageKit.ReaderAsync(h);

        using var response = await session.GetAsync($"/saved/transcript/{id}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Read the transcript", await SavesPageKit.GetAsync(session, "/saved"), StringComparison.Ordinal);
    }

    // The stored offset counts each of the two emoji before the second piece as one.
    private async Task<long> SeedAsync(SaveHarness h, string title = "Easy miles", bool archived = false)
    {
        var id = await SavesPageKit.SeedAsync(
            db, title, h.Factory.Clock.GetUtcNow(), kind: SaveKind.Episode, archived: archived);
        var text = $"{_first} {_second}";
        await using var context = db.NewContext();
        var saved = await context.SaveTexts.FindAsync([id], Ct);
        saved!.Text = text;
        saved.Segments = $"[[0,0],[{_first.Length - 1},3723]]";
        var save = await context.Saves.FindAsync([id], Ct);
        save!.ReadMinutes = 52;
        await context.SaveChangesAsync(Ct);
        return id;
    }

    private async Task NoteAsync(long saveId, string points)
    {
        await using var context = db.NewContext();
        context.SaveDigestNotes.Add(new SaveDigestNote
        {
            SaveId = saveId,
            Status = SaveNoteStatus.Ok,
            Summary = "Run slower.",
            Points = points,
            Verdict = SaveVerdict.Summary,
        });
        await context.SaveChangesAsync(Ct);
    }

    private static string Text(string html) => Space().Replace(WebUtility.HtmlDecode(Tag().Replace(html, " ")), " ");

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
