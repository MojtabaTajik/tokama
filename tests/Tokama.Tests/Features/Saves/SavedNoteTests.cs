using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary>The digest's note on <c>/saved</c>, "Write the summary", and "Saved by you" on <c>/today</c>.</summary>
public sealed class SavedNoteTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _apiKey = "sk-ant-api03-canary-key-000000000000000000";

    private static readonly DateTimeOffset _now = DigestPageSeed.Now;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_state_of_a_note_says_what_it_is()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();
        await SaveAsync("Read it", new() { Status = SaveNoteStatus.Ok, Verdict = SaveVerdict.Read }, truncated: true);
        await SaveAsync("Pruned", new() { Status = SaveNoteStatus.Ok, Verdict = SaveVerdict.Summary }, text: false, video: true, points: 2);
        await SaveAsync("Waiting", new() { Status = SaveNoteStatus.Pending, DueAt = _now });
        await SaveAsync("Declined", new() { Status = SaveNoteStatus.Failed, ErrorKind = "ai_refused" });
        await SaveAsync("Asked thrice", new() { Status = SaveNoteStatus.Failed, ErrorKind = "timeout", Retries = 3 });
        await SaveAsync("Text gone", new() { Status = SaveNoteStatus.Failed, ErrorKind = "abandoned" }, text: false);
        await SaveAsync("Bookmark", null);
        using var client = factory.CreateSignedInClient();

        var html = await client.GetStringAsync("/saved", Ct);

        var read = Row(html, "Read it");
        Assert.Contains("chip chip--ok\">Read it in full</span>", read, StringComparison.Ordinal);
        Assert.Contains("The tables are the value.", read, StringComparison.Ordinal);
        Assert.Contains("What it says.", read, StringComparison.Ordinal);
        Assert.Contains("This is a long one. The summary covers the first part only.", read, StringComparison.Ordinal);
        Assert.Contains("1 main point, with a quote from the article", read, StringComparison.Ordinal);
        // The model's own marks around the quote are not doubled.
        Assert.Contains("“words of the page number 1”", read, StringComparison.Ordinal);
        Assert.DoesNotContain("““", read, StringComparison.Ordinal);

        var pruned = Row(html, "Pruned");
        Assert.Contains("The summary is enough", pruned, StringComparison.Ordinal);
        Assert.Contains("2 main points, with quotes from the captions", pruned, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Quote from the video&#x2019;s captions, checked word for word\"", pruned, StringComparison.Ordinal);
        Assert.DoesNotContain("Link only", pruned, StringComparison.Ordinal);

        Assert.Contains("Summary being written", Row(html, "Waiting"), StringComparison.Ordinal);

        var declined = Row(html, "Declined");
        Assert.Contains("the model declined to summarize this page.", declined, StringComparison.Ordinal);
        Assert.Contains(">Write the summary</button>", declined, StringComparison.Ordinal);

        foreach (var (title, reason) in new[] { ("Asked thrice", "Anthropic was too busy to answer."), ("Text gone", "something went wrong on Tokama") })
        {
            var row = Row(html, title);
            Assert.Contains(reason, row, StringComparison.Ordinal);
            Assert.Contains("The link is kept.", row, StringComparison.Ordinal);
            Assert.DoesNotContain("Write the summary", row, StringComparison.Ordinal);
        }

        var bookmark = Row(html, "Bookmark");
        Assert.DoesNotContain("saves__note", bookmark, StringComparison.Ordinal);
        Assert.DoesNotContain("chip", bookmark, StringComparison.Ordinal);
    }

    [Theory]
    // With a press left.
    [InlineData("none", "ai_overloaded", 0, "No summary: Tokama has no API key of yours. Add your API key", true, false)]
    [InlineData("refused", "no_key", 0, "No summary: Anthropic refused your API key. Replace your API key", true, false)]
    [InlineData("unreadable", "no_key", 0, "No summary: your saved API key needs saving again. Replace your API key", true, false)]
    [InlineData("valid", "no_key", 0, "No summary yet. Your API key is saved.", false, true)]
    [InlineData("valid", "key_invalid", 0, "No summary yet. Your API key is saved.", false, true)]
    [InlineData("valid", "key_unreadable", 0, "No summary yet. Your API key is saved.", false, true)]
    [InlineData("valid", "ai_quota_exhausted", 0, "No summary: your Anthropic account is out of credit or at its spending limit.", false, true)]
    [InlineData("valid", "model_unavailable", 0, "No summary: your saved API key needs saving again. Replace your API key", true, true)]
    // With none left: no link, whatever the key.
    [InlineData("none", "ai_overloaded", 3, "No summary. The link is kept.", false, false)]
    [InlineData("refused", "no_key", 3, "No summary. The link is kept.", false, false)]
    [InlineData("valid", "no_key", 3, "No summary. The link is kept.", false, false)]
    [InlineData("valid", "ai_permission_denied", 3, "No summary: your API key isn’t allowed to use the model Tokama works with. The link is kept.", false, false)]
    // A text that is gone says so, whatever the key.
    [InlineData("none", "text_removed", 0, "No summary: Tokama no longer has this page’s text. The link is kept.", false, false)]
    [InlineData("valid", "text_removed", 0, "No summary: Tokama no longer has this page’s text. The link is kept.", false, false)]
    public async Task The_line_under_a_failed_note_and_its_button_follow_the_key_as_it_is_now(
        string key, string errorKind, short retries, string line, bool link, bool canWrite)
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        if (key != "none")
        {
            await ApiKeyRows.SeedAsync(
                db, _apiKey,
                key == "valid" ? ApiKeyStatus.Valid : ApiKeyStatus.Invalid,
                key switch { "refused" => ApiKeyInvalidReason.Refused, "unreadable" => ApiKeyInvalidReason.Unreadable, _ => null });
        }

        var id = await SaveAsync("Failed", new() { Status = SaveNoteStatus.Failed, ErrorKind = errorKind, Retries = retries },
            text: errorKind != "text_removed");

        var page = await SavesPageKit.GetAsync(session, "/saved");

        var row = Row(page, "Failed");
        var words = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(row, "<[^>]+>", " ")), "\\s+", " ");
        Assert.Contains(line, words, StringComparison.Ordinal);
        Assert.Equal(link, row.Contains("href=\"/settings/api-key\"", StringComparison.Ordinal));
        Assert.Equal(canWrite, row.Contains("Write the summary</button>", StringComparison.Ordinal));
        Assert.Equal(line.StartsWith("No summary:", StringComparison.Ordinal), row.Contains("saves__problem-icon", StringComparison.Ordinal));

        // A press from a page that is out of date: without a working key it changes and counts nothing.
        using (await WriteAsync(session, page, id))
        {
        }

        var note = await NoteAsync(id);
        Assert.Equal(
            canWrite ? (SaveNoteStatus.Pending, (short)1) : (SaveNoteStatus.Failed, retries),
            (note.Status, note.Retries));
    }

    [Fact]
    public async Task Nothing_the_model_wrote_becomes_markup()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var reader = await DigestPageSeed.CreateAsync(db);
        const string attack = "<script>alert(1)</script>";
        var note = new SaveDigestNote
        {
            Status = SaveNoteStatus.Ok,
            Verdict = SaveVerdict.Read,
            Summary = attack,
            VerdictWhy = attack,
            Points = JsonSerializer.Serialize(new[] { new { point = attack, quote = attack } }),
        };
        await SaveAsync(attack, note, keep: true);
        await reader.DigestAsync(started: _now.AddHours(-1));
        using var client = factory.CreateSignedInClient();

        foreach (var path in new[] { "/saved", "/today" })
        {
            var html = await client.GetStringAsync(path, Ct);

            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
            Assert.DoesNotContain(attack, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Write_the_summary_queues_a_failed_note_three_times()
    {
        await using var h = SaveHarness.Create(db);
        var session = await SavesPageKit.ReaderAsync(h);
        await ApiKeyRows.SeedAsync(db, _apiKey);
        var id = await SaveAsync("Failed", new() { Status = SaveNoteStatus.Failed, ErrorKind = "ai_refused", Attempts = 3 });
        var gone = await SaveAsync("Gone", new() { Status = SaveNoteStatus.Failed, ErrorKind = "ai_refused" }, text: false);
        var page = await SavesPageKit.GetAsync(session, "/saved");

        for (var time = 1; time <= 4; time++)
        {
            using var response = await WriteAsync(session, page, id);
            Assert.Equal("/saved", response.Headers.Location!.OriginalString);

            var note = await NoteAsync(id);
            if (time <= 3)
            {
                Assert.Equal(
                    (SaveNoteStatus.Pending, (short)0, (short)time, (string?)null),
                    (note.Status, note.Attempts, note.Retries, note.ErrorKind));
                Assert.NotNull(note.DueAt);
                await FailAgainAsync(id);
            }
            else
            {
                Assert.Equal((SaveNoteStatus.Failed, (short)3), (note.Status, note.Retries));
                Assert.Null(note.DueAt);
            }
        }

        using (await WriteAsync(session, page, gone))
        {
        }

        Assert.Equal(SaveNoteStatus.Failed, (await NoteAsync(gone)).Status);

        // Only a failed note is queued: a press takes no note from the worker that holds it, and pays for no finished one.
        var lease = _now.AddMinutes(4);
        var held = await SaveAsync("Held", new() { Status = SaveNoteStatus.Pending, DueAt = _now, LockedUntil = lease, Attempts = 1 });
        var done = await SaveAsync("Done", new() { Status = SaveNoteStatus.Ok, Verdict = SaveVerdict.Read });
        foreach (var saveId in new[] { held, done })
        {
            using var response = await WriteAsync(session, page, saveId);
        }

        var running = await NoteAsync(held);
        Assert.Equal(
            (SaveNoteStatus.Pending, (short)1, (short)0, (DateTimeOffset?)lease),
            (running.Status, running.Attempts, running.Retries, running.LockedUntil));
        var finished = await NoteAsync(done);
        Assert.Equal((SaveNoteStatus.Ok, (short)0, (DateTimeOffset?)null), (finished.Status, finished.Retries, finished.DueAt));
    }

    [Fact]
    public async Task Saved_by_you_shows_the_saves_made_for_the_digest_on_the_page()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var reader = await DigestPageSeed.CreateAsync(db);
        var (before, shown) = (_now.AddDays(-2), _now.AddDays(-1));
        await reader.DigestAsync(started: before);
        var digest = await reader.DigestAsync(started: shown);
        await reader.PickAsync(digest, 1, "A pick");
        // A later run that made no digest moves nothing: the page still shows the ok one.
        await reader.DigestAsync(DigestStatus.Failed, "no_key", _now.AddHours(-1));
        await SaveAsync("At the earlier start", null, at: before);
        await SaveAsync("Just after it", null, at: before.AddSeconds(1));
        await SaveAsync("At this start", new() { Status = SaveNoteStatus.Failed, ErrorKind = "no_key" }, at: shown);
        await SaveAsync("After this start", null, at: shown.AddSeconds(1));
        await SaveAsync("Archived", null, at: shown.AddHours(-1), archived: true);
        using var client = factory.CreateSignedInClient();

        var html = await client.GetStringAsync("/today", Ct);

        var block = Block(html);
        Assert.Equal(["At this start", "Just after it"], Titles(block));
        Assert.Contains("No summary. <a href=\"/saved\">Open Saved</a>", block, StringComparison.Ordinal);
        // Under an ok digest a save without a note is about to get one.
        Assert.Contains("Summary being written", block, StringComparison.Ordinal);
        Assert.Contains("href=\"/saved\">All saved</a>", block, StringComparison.Ordinal);
        Assert.True(html.IndexOf("saves-today", StringComparison.Ordinal) < html.IndexOf("digest-page__end", StringComparison.Ordinal));
        Assert.True(html.IndexOf("A pick", StringComparison.Ordinal) < html.IndexOf("saves-today", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DigestStatus.Ok)]
    [InlineData(DigestStatus.Failed)]
    [InlineData(DigestStatus.Skipped)]
    public async Task A_first_digest_reaches_back_seven_days_and_shows_ten_at_most(DigestStatus status)
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var reader = await DigestPageSeed.CreateAsync(db);
        var started = _now.AddHours(-1);
        await reader.DigestAsync(status, status == DigestStatus.Ok ? null : "key_invalid", started);
        await SaveAsync("Too old", null, at: started.AddDays(-7));
        for (var i = 0; i < 11; i++)
        {
            await SaveAsync($"Save {i}", null, at: started.AddDays(-6).AddMinutes(i));
        }

        using var client = factory.CreateSignedInClient();

        var block = Block(await client.GetStringAsync("/today", Ct));

        Assert.Equal(Enumerable.Range(1, 10).Reverse().Select(i => $"Save {i}"), Titles(block));
        var expected = status == DigestStatus.Ok ? "Summary being written" : "Your next digest summarizes it";
        Assert.Contains(expected, block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Today_has_no_block_with_nothing_to_show_or_with_the_feature_off()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.DigestAsync(started: _now.AddHours(-1));
        await using var on = new TokamaWebFactory(db.ConnectionString);
        using (var client = on.CreateSignedInClient())
        {
            Assert.DoesNotContain("saves-today", await client.GetStringAsync("/today", Ct), StringComparison.Ordinal);
        }

        await SaveAsync("Saved", null, at: _now.AddHours(-2));
        await using var off = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["Saves:Enabled"] = "false" });
        using var other = off.CreateSignedInClient();

        Assert.DoesNotContain("saves-today", await other.GetStringAsync("/today", Ct), StringComparison.Ordinal);
    }

    /// <summary>A save with its note; an ok note gets the usual words unless <paramref name="keep"/> says they are set.</summary>
    private async Task<long> SaveAsync(
        string title, SaveDigestNote? note, DateTimeOffset? at = null, bool text = true, bool video = false,
        bool truncated = false, bool archived = false, int points = 1, bool keep = false)
    {
        var id = await SavesPageKit.SeedAsync(
            db, title, at ?? _now.AddHours(-2), text: text, kind: video ? SaveKind.Video : SaveKind.Page, archived: archived);
        await using var context = db.NewContext();
        if (truncated)
        {
            await context.Saves.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Truncated, true), Ct);
        }

        if (note is null)
        {
            return id;
        }

        note.SaveId = id;
        if (note.Status == SaveNoteStatus.Ok && !keep)
        {
            note.Summary = "What it says.";
            note.VerdictWhy = "The tables are the value.";
            note.Points = JsonSerializer.Serialize(
                Enumerable.Range(1, points).Select(i => new { point = $"Point {i}.", quote = $"“words of the page number {i}”" }));
        }

        context.SaveDigestNotes.Add(note);
        await context.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<SaveDigestNote> NoteAsync(long saveId)
    {
        await using var context = db.NewContext();
        return await context.SaveDigestNotes.AsNoTracking().SingleAsync(n => n.SaveId == saveId, Ct);
    }

    private async Task FailAgainAsync(long saveId)
    {
        await using var context = db.NewContext();
        await context.SaveDigestNotes.Where(n => n.SaveId == saveId).ExecuteUpdateAsync(
            s => s.SetProperty(n => n.Status, SaveNoteStatus.Failed)
                .SetProperty(n => n.ErrorKind, "ai_refused")
                .SetProperty(n => n.DueAt, (DateTimeOffset?)null),
            Ct);
    }

    // The calls of the last 24 hours, against the limit: below it, and reached.
    [Theory]
    [InlineData(2, 1, null)]
    [InlineData(2, 2, "Its summary is waiting. Tokama writes up to 2 summaries a day.")]
    [InlineData(1, 1, "Its summary is waiting. Tokama writes up to 1 summary a day.")]
    public async Task A_note_that_the_limit_holds_back_says_that_it_waits(int perDay, int calls, string? sentence)
    {
        await using var factory = new TokamaWebFactory(
            db.ConnectionString,
            new Dictionary<string, string?> { ["Saves:NotesPerDay"] = perDay.ToString(CultureInfo.InvariantCulture) });
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();
        await reader.DigestAsync(started: _now.AddHours(-1));
        await using (var context = db.NewContext())
        {
            await context.SaveNoteCalls.ExecuteDeleteAsync(Ct);
            context.SaveNoteCalls.AddRange(
                Enumerable.Range(0, calls).Select(_ => new SaveNoteCall { CalledAt = factory.Clock.GetUtcNow() }));
            await context.SaveChangesAsync(Ct);
        }

        var lease = factory.Clock.GetUtcNow().AddMinutes(4);
        foreach (var archived in new[] { false, true })
        {
            await SaveAsync("Queued", new() { Status = SaveNoteStatus.Pending, DueAt = _now }, archived: archived);
            await SaveAsync(
                "Being written", new() { Status = SaveNoteStatus.Pending, DueAt = _now, LockedUntil = lease },
                archived: archived);
            await SaveAsync(
                "Text gone", new() { Status = SaveNoteStatus.Pending, DueAt = _now }, text: false,
                archived: archived);
        }

        await SaveAsync("Not marked", null);
        using var client = factory.CreateSignedInClient();

        var saved = await client.GetStringAsync("/saved", Ct);
        var archive = await client.GetStringAsync("/saved/archive", Ct);
        var today = Block(await client.GetStringAsync("/today", Ct));

        var expected = sentence ?? "Summary being written";
        foreach (var page in new[] { saved, archive, today })
        {
            Assert.Contains(expected, Row(page, "Queued"), StringComparison.Ordinal);
            Assert.Equal(sentence is null, Row(page, "Queued").Contains("Summary being written", StringComparison.Ordinal));
            Assert.Contains("Summary being written", Row(page, "Being written"), StringComparison.Ordinal);
            Assert.DoesNotContain("is waiting", Row(page, "Being written"), StringComparison.Ordinal);
        }

        Assert.Contains(expected, Row(today, "Not marked"), StringComparison.Ordinal);
        Assert.DoesNotContain("chip", Row(saved, "Not marked"), StringComparison.Ordinal);
        Assert.DoesNotContain("is waiting", Row(saved, "Not marked"), StringComparison.Ordinal);
        foreach (var page in new[] { saved, archive })
        {
            var gone = WebUtility.HtmlDecode(Row(page, "Text gone"));
            Assert.Contains("Tokama no longer has this page’s text.", gone, StringComparison.Ordinal);
            Assert.Contains("The link is kept.", gone, StringComparison.Ordinal);
            Assert.DoesNotContain("Write the summary", gone, StringComparison.Ordinal);
        }

        Assert.Contains("No summary. <a href=\"/saved\">Open Saved</a>", Row(today, "Text gone"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_archive_says_why_and_has_no_button()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.ReadyAsync();
        await SaveAsync("Put away", new() { Status = SaveNoteStatus.Failed, ErrorKind = "ai_refused" }, archived: true);
        using var client = factory.CreateSignedInClient();

        var row = Row(await client.GetStringAsync("/saved/archive", Ct), "Put away");

        Assert.Contains("the model declined to summarize this page.", row, StringComparison.Ordinal);
        Assert.DoesNotContain("Write the summary", row, StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> WriteAsync(HttpClient session, string page, long saveId) =>
        SignInTestClient.PostFormAsync(session, "/saved?handler=write", page, ("saveId", saveId.ToString(CultureInfo.InvariantCulture)));

    private static string Row(string html, string title) =>
        Assert.Single(Regex.Matches(html, """<article class="saves__item"[^>]*>.*?</article>""", RegexOptions.Singleline),
            m => Titles(m.Value) is [var only] && only == title).Value;

    private static string Block(string html) =>
        Regex.Match(html, """<section class="saves-today".*?</section>""", RegexOptions.Singleline).Value;

    private static string[] Titles(string html) =>
        [.. Regex.Matches(html, """<h[23] class="saves__title">(.*?)</h[23]>""", RegexOptions.Singleline)
            .Select(m => WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]+>", "")).Trim())];
}
