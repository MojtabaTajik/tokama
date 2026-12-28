using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Secrets;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.ApiKeys;

/// <summary>The one test that matters most: the key never leaves, on any path.</summary>
public sealed partial class ApiKeyLeakTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_key_is_in_no_response_header_log_exception_or_stored_text()
    {
        var guid = Guid.NewGuid().ToString("N");
        var canary = $"sk-ant-api03-{guid}-CANARY";
        string[] needles = [canary, guid];
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedScheduleAsync(db, "Europe/Amsterdam", ApiKeyRows.Noon.AddDays(1));

        var seen = new List<string>();
        var pages = new List<string>();
        void Keep(HttpResponseMessage response, string body)
        {
            seen.Add(response.ToString());
            seen.Add(body);
            if (response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                pages.Add(body);
            }
        }

        async Task<HttpResponseMessage> Get(HttpClient client, string path)
        {
            var response = await client.GetAsync(path, Ct);
            Keep(response, await response.Content.ReadAsStringAsync(Ct));
            return response;
        }

        async Task<HttpResponseMessage> Save(HttpClient client, string key)
        {
            var response = await ApiKeyWebHarness.PostSaveAsync(client, key);
            Keep(response, await response.Content.ReadAsStringAsync(Ct));
            if (response.StatusCode == HttpStatusCode.Redirect)
            {
                await Get(client, response.Headers.Location!.OriginalString);
            }

            return response;
        }

        StubStep[] steps =
        [
            StubStep.Respond("keycheck-invalid-key"),   // 3
            StubStep.NetworkFailure(),                  // 4
            StubStep.Respond("keycheck-ok"),            // 5
            StubStep.Respond("keycheck-invalid-key"),   // 7
            StubStep.Respond("keycheck-ok"),            // 10
        ];
        var digestLogs = new CapturingLoggerProvider();
        IReadOnlyList<string> webLines;
        await using (var web = ApiKeyWebHarness.Create(db, steps))
        {
            using var client = web.Client(userId, follow: false);
            await Get(client, ApiKeyWebHarness.Page);                       // 1
            await Save(client, $"{canary} x");                              // 2 shape
            await Save(client, canary);                                     // 3 refused
            await Save(client, canary);                                     // 4 unreachable
            await Save(client, canary);                                     // 5 valid, then the redirect
            await Get(client, $"{ApiKeyWebHarness.Page}?replace=1");        // 6
            await Save(client, canary);                                     // 7 refused while replacing
            await Get(client, $"{ApiKeyWebHarness.Page}?delete=1");         // 8
            var deleted = await ApiKeyWebHarness.PostDeleteAsync(client);   // 9
            Keep(deleted, await deleted.Content.ReadAsStringAsync(Ct));
            await Save(client, canary);                                     // 10 valid again

            // 11 and 12: the digest host reads, marks, and meets a corrupted envelope.
            var clock = new FakeTimeProvider(ApiKeyRows.Noon);
            using var digest = TestHosts.BuildDigest(
                db.ConnectionString, null, b =>
                {
                    b.Logging.AddProvider(digestLogs);
                    b.Services.AddSingleton<TimeProvider>(clock);
                });
            using var scope = digest.Services.CreateScope();
            var source = scope.ServiceProvider.GetRequiredService<IApiKeySource>();
            var resolved = await source.GetAsync(Ct);
            Assert.Equal(canary, resolved!.Key);
            await source.MarkRefusedAsync(resolved, Ct);
            await using (var context = db.NewContext())
            {
                await context.ApiKeys.ExecuteUpdateAsync(
                    u => u.SetProperty(k => k.Status, ApiKeyStatus.Valid).SetProperty(k => k.InvalidReason, (ApiKeyInvalidReason?)null),
                    Ct);
            }

            await ApiKeyRows.CorruptAsync(db);
            var failure = await Assert.ThrowsAsync<SecretUnreadableException>(() => source.GetAsync(Ct));
            seen.Add(failure.ToString());

            webLines = web.Logs.Lines;
            await Get(client, ApiKeyWebHarness.Page);
        }

        // 13: a protector that fails: the 500 page and the logs say nothing of the key.
        List<string> crashLines;
        await using (var crash = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")], s =>
        {
            s.RemoveAll<ISecretProtector>();
            s.AddSingleton<ISecretProtector>(new ThrowingProtector());
        }))
        {
            var other = TestOwner.Id;
            using var client = crash.Client(other, follow: false);
            var response = await ApiKeyWebHarness.PostSaveAsync(client, canary);
            Keep(response, await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            crashLines = [.. crash.Logs.Lines];
        }

        var row = await ApiKeyRows.ReadAsync(db);
        var everything = seen.Concat(webLines).Concat(digestLogs.Lines).Concat(crashLines).ToList();

        Assert.True(webLines.Count > 0 && digestLogs.Lines.Count > 0 && crashLines.Count > 0);
        foreach (var needle in needles)
        {
            Assert.DoesNotContain(everything, text => text.Contains(needle, StringComparison.Ordinal));
        }

        Assert.NotEmpty(pages);
        foreach (var page in pages)
        {
            foreach (Match input in KeyInputRegex().Matches(page))
            {
                Assert.Contains("value=\"\"", input.Value, StringComparison.Ordinal);
                Assert.Single(Regex.Matches(input.Value, "value="));
            }
        }

        foreach (var needle in needles)
        {
            Assert.False(row!.Ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0);
        }

        Assert.All(
            [row!.Provider, row.Model, row.Last4],
            text => Assert.DoesNotContain(guid, text, StringComparison.Ordinal));
        Assert.Equal("NARY", row.Last4);
    }

    [GeneratedRegex("""<input[^>]*name="key"[^>]*>""")]
    private static partial Regex KeyInputRegex();

    private sealed class ThrowingProtector : ISecretProtector
    {
        public byte[] Protect(string name, string secret) => throw new InvalidOperationException("boom");

        public string Unprotect(string name, byte[] stored) => throw new InvalidOperationException("boom");
    }
}
