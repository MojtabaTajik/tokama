using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Secrets;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.ApiKeys;

/// <summary>The digest host reads what the web host saved, and marks a key invalid only for the right reason.</summary>
public sealed class ApiKeySourceTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _keyA = "sk-ant-api03-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA-4f2a";
    private const string _keyB = "sk-ant-api03-BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB-9c1d";

    private static readonly DateTimeOffset _digestNow = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);

    private static string Email() => $"{Guid.NewGuid():N}@example.test";

    private static IHost Digest(FakeTimeProvider clock, TestDb db) =>
        TestHosts.BuildDigest(db.ConnectionString, configure: b => b.Services.AddSingleton<TimeProvider>(clock));

    private static async Task<ResolvedApiKey?> GetAsync(IHost host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IApiKeySource>().GetAsync(TestContext.Current.CancellationToken);
    }

    private static async Task MarkRefusedAsync(IHost host, ResolvedApiKey key)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IApiKeySource>().MarkRefusedAsync(key, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_key_the_web_host_saved_is_read_by_the_digest_host()
    {
        var userId = TestOwner.Id;
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);
        using var digest = Digest(new FakeTimeProvider(_digestNow), db);

        var saved = await ApiKeyWebHarness.PostSaveAsync(client, _keyA);
        var resolved = await GetAsync(digest);

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.NotNull(resolved);
        Assert.Equal("anthropic", resolved.Provider);
        Assert.Equal("claude-sonnet-5-6", resolved.Model);
        Assert.Equal(_keyA, resolved.Key);
    }

    [Fact]
    public void A_resolved_key_shows_no_key_in_text_or_json()
    {
        var resolved = new ResolvedApiKey("anthropic", "claude-sonnet-5-6", _keyA, "1");

        var texts = new[]
        {
            resolved.ToString(),
            JsonSerializer.Serialize(resolved),
            JsonSerializer.Serialize(resolved, JsonSerializerOptions.Web),
        };

        Assert.All(texts, t =>
        {
            Assert.DoesNotContain(_keyA, t, StringComparison.Ordinal);
            Assert.DoesNotContain("Key", t, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task A_refused_key_stops_digests_and_the_page_says_who_refused_it_once()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _keyA);
        await ApiKeyRows.SeedScheduleAsync(db, "Europe/Amsterdam", ApiKeyRows.Noon.AddDays(1));
        var clock = new FakeTimeProvider(_digestNow);
        using var digest = Digest(clock, db);
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId);

        var key = await GetAsync(digest);
        await MarkRefusedAsync(digest, key!);
        clock.Advance(TimeSpan.FromHours(1));
        await MarkRefusedAsync(digest, key!);
        var row = await ApiKeyRows.ReadAsync(db);
        var text = await ApiKeyWebHarness.TextAsync(await client.GetAsync(ApiKeyWebHarness.Page, TestContext.Current.CancellationToken));

        Assert.Null(await GetAsync(digest));
        Assert.Equal(ApiKeyStatus.Invalid, row!.Status);
        Assert.Equal(ApiKeyInvalidReason.Refused, row.InvalidReason);
        Assert.Equal(_digestNow, row.UpdatedAt);
        Assert.Contains("Your key stopped working", text, StringComparison.Ordinal);
        Assert.Contains("Anthropic refused the key ending in <span class=\"u-nowrap\">…4f2a</span> today at 07:00, so digests have stopped.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Your key is working", text, StringComparison.Ordinal);
        Assert.Contains("name=\"key\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_of_an_older_key_never_marks_a_key_saved_since()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _keyA);
        using var digest = Digest(new FakeTimeProvider(_digestNow), db);
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId, follow: false);

        var first = await GetAsync(digest);
        web.Clock.Advance(TimeSpan.FromMinutes(1));
        await ApiKeyWebHarness.PostSaveAsync(client, _keyB);
        await MarkRefusedAsync(digest, first!);

        Assert.Equal(ApiKeyStatus.Valid, (await ApiKeyRows.ReadAsync(db))!.Status);
        var second = await GetAsync(digest);
        Assert.Equal(_keyB, second!.Key);

        await MarkRefusedAsync(digest, second);

        Assert.Equal(ApiKeyStatus.Invalid, (await ApiKeyRows.ReadAsync(db))!.Status);
    }

    [Fact]
    public async Task An_unreadable_envelope_marks_its_row_and_a_new_save_clears_the_reason()
    {
        var userId = TestOwner.Id;
        await ApiKeyRows.SeedAsync(db, _keyA);
        await ApiKeyRows.SeedScheduleAsync(db, "Europe/Amsterdam", ApiKeyRows.Noon.AddDays(1));
        await ApiKeyRows.CorruptAsync(db);
        using var digest = Digest(new FakeTimeProvider(_digestNow), db);
        await using var web = ApiKeyWebHarness.Create(db, [StubStep.Respond("keycheck-ok")]);
        using var client = web.Client(userId);

        await Assert.ThrowsAsync<SecretUnreadableException>(() => GetAsync(digest));
        var marked = await ApiKeyRows.ReadAsync(db);
        var text = await ApiKeyWebHarness.TextAsync(await client.GetAsync(ApiKeyWebHarness.Page, TestContext.Current.CancellationToken));
        await ApiKeyWebHarness.PostSaveAsync(client, _keyB);
        var saved = await ApiKeyRows.ReadAsync(db);

        Assert.Equal(ApiKeyStatus.Invalid, marked!.Status);
        Assert.Equal(ApiKeyInvalidReason.Unreadable, marked.InvalidReason);
        Assert.Equal(_digestNow, marked.UpdatedAt);
        Assert.Contains("Save your key again", text, StringComparison.Ordinal);
        Assert.Contains(
            "Tokama can’t read its stored copy of the key ending in <span class=\"u-nowrap\">…4f2a</span>, so digests stopped today at 07:00. The fault is ours, not your key’s.",
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain("refused", text, StringComparison.Ordinal);
        Assert.Equal(ApiKeyStatus.Valid, saved!.Status);
        Assert.Null(saved.InvalidReason);
    }

    [Fact]
    public async Task An_unreadable_read_never_marks_a_key_saved_meanwhile()
    {
        await ApiKeyRows.SeedAsync(db, _keyA);
        var fresh = TestSecrets.For(db.ConnectionString).Protect(SecretNames.ApiKey, _keyB);
        using var digest = TestHosts.BuildDigest(
            db.ConnectionString,
            configure: b => b.Services.AddSingleton<ISecretProtector>(new SavesThenFails(db, fresh)));

        await Assert.ThrowsAsync<SecretUnreadableException>(() => GetAsync(digest));

        var row = await ApiKeyRows.ReadAsync(db);
        Assert.Equal(ApiKeyStatus.Valid, row!.Status);
        Assert.Equal(fresh, row.Ciphertext);
    }

    /// <summary>A save that lands between the read and the mark: a new ciphertext is written, then this read fails.</summary>
    private sealed class SavesThenFails(TestDb db, byte[] fresh) : ISecretProtector
    {
        public byte[] Protect(string name, string secret) => throw new NotSupportedException();

        public string Unprotect(string name, byte[] stored)
        {
            using var context = db.NewContext();
            context.ApiKeys.ExecuteUpdate(u => u.SetProperty(k => k.Ciphertext, fresh));
            throw new SecretUnreadableException();
        }
    }

}
