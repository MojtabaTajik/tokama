using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Digests.Run;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Digests;

/// <summary>
/// The real app with the digest workers only and the real Anthropic provider, with the HTTP calls answered by a stub, a fake clock and every
/// log line captured. A test runs one poll itself with <see cref="RunAsync"/>, so no worker races it; only the tests of
/// the worker start the host.
/// </summary>
internal sealed class DigestHarness : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);

    private static readonly string _fixtures = Path.Combine(AppContext.BaseDirectory, "Shared", "Ai", "Providers", "Anthropic", "Fixtures");

    private readonly IHost _host;

    public Task StartAsync() => _host.StartAsync(TestContext.Current.CancellationToken);

    public Task StopAsync() => _host.StopAsync(TestContext.Current.CancellationToken);

    private DigestHarness(IHost host, RecordedHttpHandler handler, CapturingLoggerProvider logs, FakeTimeProvider clock)
    {
        _host = host;
        Handler = handler;
        Logs = logs;
        Clock = clock;
    }

    public RecordedHttpHandler Handler { get; }

    public CapturingLoggerProvider Logs { get; }

    public FakeTimeProvider Clock { get; }

    public IServiceProvider Services => _host.Services;

    /// <summary>The host as an app, for a test that asks it over HTTP: it maps nothing until the test says so.</summary>
    public WebApplication App => (WebApplication)_host;

    public static DigestHarness Create(
        TestDb db, IEnumerable<StubStep> steps, IReadOnlyDictionary<string, string?>? settings = null, FakeTimeProvider? clock = null,
        Action<IServiceCollection>? services = null)
    {
        clock ??= new FakeTimeProvider(Now);
        var handler = new RecordedHttpHandler(_fixtures, steps);
        var logs = new CapturingLoggerProvider();
        var host = TestHosts.BuildDigest(db.ConnectionString, settings, builder =>
        {
            builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.ConfigureAll<HttpClientFactoryOptions>(
                o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = handler));
            services?.Invoke(builder.Services);
        });
        return new DigestHarness(host, handler, logs, clock);
    }

    /// <summary>One poll of the worker: claims what is due and runs it to the end.</summary>
    public Task<int> RunAsync() => Services.GetRequiredService<DigestRunner>().RunDueAsync(TestContext.Current.CancellationToken);

    /// <summary>The user message of request <paramref name="index"/>.</summary>
    public string UserMessage(int index)
    {
        using var body = JsonDocument.Parse(Handler.Requests[index].Body);
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        return content.ValueKind == JsonValueKind.String ? content.GetString()! : content[0].GetProperty("text").GetString()!;
    }

    public void Dispose() => _host.Dispose();

    /// <summary>An answer of the model: the recorded success envelope with this text and usage.</summary>
    public static StubStep Answer(string text, int inputTokens = 1200, int outputTokens = 340, int cacheRead = 0, int cacheWrite = 0)
    {
        var recorded = RecordedFixture.Load(_fixtures, "complete-ok");
        var body = JsonNode.Parse(recorded.Body)!;
        body["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        var usage = body["usage"]!;
        usage["input_tokens"] = inputTokens;
        usage["output_tokens"] = outputTokens;
        usage["cache_read_input_tokens"] = cacheRead;
        usage["cache_creation_input_tokens"] = cacheWrite;
        usage["cache_creation"]!["ephemeral_5m_input_tokens"] = cacheWrite;
        return StubStep.Respond("complete-ok") with { Inline = recorded with { Body = body.ToJsonString() } };
    }

    /// <summary>The recorded 429 with another <c>retry-after</c>.</summary>
    public static StubStep RateLimited(string retryAfterSeconds)
    {
        var recorded = RecordedFixture.Load(_fixtures, "error-rate-limited");
        var headers = new Dictionary<string, string>(recorded.Headers) { ["retry-after"] = retryAfterSeconds };
        return StubStep.Respond("error-rate-limited") with { Inline = recorded with { Headers = headers } };
    }
}
