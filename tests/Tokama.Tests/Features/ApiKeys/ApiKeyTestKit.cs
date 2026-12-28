using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Secrets;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.ApiKeys;

/// <summary>
/// The real web host for the API key page with the provider's HTTP calls answered by a stub (no network), every log
/// line captured, and a fake clock.
/// </summary>
internal sealed partial class ApiKeyWebHarness : IAsyncDisposable
{
    public const string Page = "/settings/api-key";

    public static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "Shared", "Ai", "Providers", "Anthropic", "Fixtures");

    private readonly TokamaWebFactory _root;

    private ApiKeyWebHarness(TokamaWebFactory root, WebApplicationFactory<Tokama.Web.Program> factory, RecordedHttpHandler handler, CapturingLoggerProvider logs)
    {
        _root = root;
        Factory = factory;
        Handler = handler;
        Logs = logs;
    }

    public WebApplicationFactory<Tokama.Web.Program> Factory { get; }

    public RecordedHttpHandler Handler { get; }

    public CapturingLoggerProvider Logs { get; }

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock => _root.Clock;

    public static ApiKeyWebHarness Create(
        TestDb db, IEnumerable<StubStep> steps, Action<IServiceCollection>? configure = null, string? dataFolder = null)
    {
        var root = new TokamaWebFactory(
            db.ConnectionString,
            dataFolder is null ? null : new Dictionary<string, string?> { ["Shared:DataFolder"] = dataFolder });
        var handler = new RecordedHttpHandler(FixtureDirectory, steps);
        var logs = new CapturingLoggerProvider();
        var factory = root.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            services.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(h => h.PrimaryHandler = handler));
            configure?.Invoke(services);
        }));
        return new ApiKeyWebHarness(root, factory, handler, logs);
    }

    /// <summary>A signed-in client on https. With <paramref name="follow"/> false, redirects come back as they are.</summary>
    public HttpClient Client(long userId, bool follow = true)
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = follow,
            BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        return client;
    }

    /// <summary>A token from a page state that always has a form: the replace form (or the first form when there is no key).</summary>
    public static async Task<string> TokenAsync(HttpClient client)
    {
        var html = await client.GetStringAsync(Page + "?replace=1", TestContext.Current.CancellationToken);
        var token = TokenRegex().Match(html).Groups[1].Value;
        Assert.NotEmpty(token);
        return token;
    }

    /// <summary>Posts the save form with a token from the page. <paramref name="extra"/> adds form fields.</summary>
    public static async Task<HttpResponseMessage> PostSaveAsync(
        HttpClient client, string? key, string? model = null, params (string Name, string Value)[] extra)
    {
        var token = await TokenAsync(client);
        List<KeyValuePair<string, string>> form = [new("__RequestVerificationToken", token)];
        if (key is not null)
        {
            form.Add(new("key", key));
        }

        if (model is not null)
        {
            form.Add(new("model", model));
        }

        form.AddRange(extra.Select(e => new KeyValuePair<string, string>(e.Name, e.Value)));
        return await client.PostAsync($"{Page}?handler=Save", new FormUrlEncodedContent(form), TestContext.Current.CancellationToken);
    }

    public static async Task<HttpResponseMessage> PostDeleteAsync(HttpClient client)
    {
        var token = await TokenAsync(client);
        return await client.PostAsync(
            $"{Page}?handler=Delete",
            new FormUrlEncodedContent([new("__RequestVerificationToken", token)]),
            TestContext.Current.CancellationToken);
    }

    public static async Task<string> TextAsync(HttpResponseMessage response) =>
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _root.DisposeAsync();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();
}

/// <summary>Rows the API key tests seed and read back as the superuser.</summary>
internal static class ApiKeyRows
{
    public static readonly DateTimeOffset Noon = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A row whose ciphertext a host on this database really decrypts.</summary>
    public static async Task SeedAsync(
        TestDb db, string key, ApiKeyStatus status = ApiKeyStatus.Valid, ApiKeyInvalidReason? reason = null,
        DateTimeOffset? checkedAt = null)
    {
        var stored = TestSecrets.For(db.ConnectionString).Protect(SecretNames.ApiKey, key);
        await using var context = db.NewContext();
        context.ApiKeys.Add(new ApiKey
        {
            Provider = "anthropic",
            Model = "claude-sonnet-5-6",
            Ciphertext = stored,
            Last4 = key[^4..],
            Status = status,
            InvalidReason = reason,
            CheckedAt = checkedAt ?? Noon.AddHours(-1),
            UpdatedAt = checkedAt ?? Noon.AddHours(-1),
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public static async Task<ApiKey?> ReadAsync(TestDb db)
    {
        await using var context = db.NewContext();
        return await context.ApiKeys.AsNoTracking().SingleOrDefaultAsync(TestContext.Current.CancellationToken);
    }

    public static async Task SeedScheduleAsync(TestDb db, string zone, DateTimeOffset nextDueAt)
    {
        await using var context = db.NewContext();
        context.Schedules.Add(new Schedule
        {
            TimeZone = zone,
            Days = [1, 2, 3, 4, 5, 6, 7],
            Times = [new TimeOnly(7, 0)],
            NextDueAt = nextDueAt,
            UpdatedAt = Noon,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public static async Task SeedDigestAsync(
        TestDb db, DigestStatus status, DateTimeOffset startedAt, DateTimeOffset? finishedAt, decimal cost = 0)
    {
        await using var context = db.NewContext();
        context.Digests.Add(new DigestRow
        {
            Status = status,
            Trigger = DigestTrigger.Schedule,
            WindowStart = startedAt.AddHours(-24),
            WindowEnd = startedAt,
            StartedAt = startedAt,
            FinishedAt = finishedAt,
            CostUsd = cost,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Changes the last byte of the stored key, which a page cannot do.</summary>
    public static async Task CorruptAsync(TestDb db)
    {
        await using var context = db.NewContext();
        var row = context.ApiKeys;
        var stored = await row.Select(k => k.Ciphertext).SingleAsync(TestContext.Current.CancellationToken);
        stored[^1] ^= 1;
        await row.ExecuteUpdateAsync(u => u.SetProperty(k => k.Ciphertext, stored), TestContext.Current.CancellationToken);
    }
}
