using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Saves.DigestNote;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Saves;

/// <summary>Nothing a reader saves, and nothing the model writes about it, reaches a log.</summary>
public sealed class SaveLogTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_save_api_and_the_note_worker_log_no_content_and_no_token()
    {
        // More than any host logs by default, the framework's own lines included.
        (string, string)[] everything =
        [
            ("Logging:LogLevel:Default", "Trace"),
            ("Logging:LogLevel:Microsoft.AspNetCore", "Trace"),
            ("Logging:LogLevel:Microsoft.EntityFrameworkCore", "Trace"),
            ("Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command", "Trace"),
        ];
        await using var web = SaveHarness.Create(db, everything);
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, DigestWorld.ApiKey);
        var world = DigestWorld.For(db, userId);
        await world.SqlAsync($"UPDATE api_keys SET model = {DigestWorld.Model}");
        var token = await web.CreateTokenAsync();
        using var client = web.Client(token);
        const string text =
            "canary-page-text: the team measured tail latency for a week. Median latency fell by half after the change. "
            + "The fix was a smaller connection pool. Nothing else in the service was touched by anybody at all.";
        object Page(int number, string? title = "The canary-title") =>
            SaveHarness.Page($"https://canary-host.example.org/canary-path/{number}?q=canary-query", title, text);

        // Accepted, sent again, refused, sent with a wrong token.
        var (first, _) = await SaveHarness.ReadAsync(await SaveHarness.PostAsync(client, Page(1)), HttpStatusCode.Created);
        await SaveHarness.ReadAsync(await SaveHarness.PostAsync(client, Page(1)), HttpStatusCode.OK);
        using (var refused = await SaveHarness.PostAsync(client, new { url = "canary-not-an-address", title = "canary-title", kind = "page", text }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using (var wrong = web.Client("tks_canary" + token))
        using (var unknown = await SaveHarness.PostAsync(wrong, Page(2)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        }

        // One note written, one answer that fails the checks, one error that quotes what was sent.
        var good = JsonSerializer.Serialize(new
        {
            summary = "The canary-summary.",
            points = new[] { new { point = "The canary-point.", quote = "Median latency fell by half after the change." } },
            verdict = "read",
            why = "The canary-why.",
        });
        var quoting = RecordedFixture.Load(
            Path.Combine(AppContext.BaseDirectory, "Shared", "Ai", "Providers", "Anthropic", "Fixtures"), "error-bad-request")
            with
        { Body = """{"type":"error","error":{"type":"invalid_request_error","message":"canary-echo of canary-page-text"}}""" };
        var clock = new FakeTimeProvider(web.Factory.Clock.GetUtcNow().AddMinutes(1));
        using var digest = DigestHarness.Create(
            db,
            [
                DigestHarness.Answer(good),
                DigestHarness.Answer("canary-answer is no object"),
                StubStep.Respond("error-bad-request") with { Inline = quoting },
                DigestHarness.Answer(good),
            ],
            everything.ToDictionary(s => s.Item1, s => (string?)s.Item2),
            clock);
        var worker = digest.Services.GetServices<IHostedService>().OfType<SaveNoteWorker>().Single();
        await world.EarlierDigestAsync(clock.GetUtcNow());
        Assert.Equal(1, await worker.RunDueAsync(Ct));
        foreach (var number in new[] { 3, 4 })
        {
            // A digest after each save, so that one pass writes one note and the answers keep their order.
            await SaveHarness.ReadAsync(await SaveHarness.PostAsync(client, Page(number)), HttpStatusCode.Created);
            clock.Advance(TimeSpan.FromMinutes(1));
            await world.EarlierDigestAsync(clock.GetUtcNow());
            Assert.Equal(1, await worker.RunDueAsync(Ct));
        }

        await using (var context = db.NewContext())
        {
            Assert.Equal(1, await context.SaveDigestNotes.CountAsync(n => n.Status == SaveNoteStatus.Ok, Ct));
            Assert.Equal(2, await context.SaveDigestNotes.CountAsync(n => n.Status == SaveNoteStatus.Failed, Ct));
        }

        // A crash whose database message quotes the row: the worker logs the type and the stack only.
        await world.SqlAsync($$"""
            CREATE FUNCTION quote_the_row() RETURNS trigger LANGUAGE plpgsql
            AS $f$ BEGIN RAISE EXCEPTION 'canary-row: %', NEW.summary; END $f$;
            CREATE TRIGGER quote_the_row BEFORE UPDATE ON save_digest_notes
            FOR EACH ROW WHEN (NEW.status = 'ok') EXECUTE FUNCTION quote_the_row()
            """);
        await SaveHarness.ReadAsync(await SaveHarness.PostAsync(client, Page(5)), HttpStatusCode.Created);
        clock.Advance(TimeSpan.FromMinutes(1));
        await world.EarlierDigestAsync(clock.GetUtcNow());
        Assert.Equal(1, await worker.RunDueAsync(Ct));

        using (var undone = await client.DeleteAsync($"/api/saves/{first}", Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, undone.StatusCode);
        }

        // The code a browser held before connecting again removes itself.
        using (var disconnected = await client.DeleteAsync("/api/saves/connection", Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, disconnected.StatusCode);
        }

        var lines = web.Factory.Logs.Lines.Concat(digest.Logs.Lines).ToList();
        // Controls: the framework's lines are on, and the lines that say what happened are there.
        Assert.Contains(lines, line => line.Contains("Executed DbCommand", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("Microsoft.AspNetCore.Routing", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains($"Saved {first}", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("No note for save", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Note run for save", StringComparison.Ordinal));
        var secret = token["tks_".Length..];
        Assert.DoesNotContain(
            lines,
            line => line.Contains("canary", StringComparison.OrdinalIgnoreCase)
                || line.Contains(secret, StringComparison.Ordinal)
                || line.Contains("tail latency", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Median latency", StringComparison.OrdinalIgnoreCase)
                || line.Contains("connection pool", StringComparison.OrdinalIgnoreCase));
    }
}
