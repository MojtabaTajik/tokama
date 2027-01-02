using System.Globalization;
using System.Net;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Notifications.Push;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Secrets;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.Ai;

namespace Tokama.Tests.Features.Notifications;

/// <summary>
/// The worker's pass on the real host, against a stand-in for the push service. No mail account is connected: push
/// does not ask for one.
/// </summary>
public sealed class PushSendingTests(TestDb db) : IClassFixture<TestDb>, IDisposable
{
    private static readonly DateTimeOffset _now = DigestHarness.Now;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(_now);
    private readonly FakePushService _service = new();
    private readonly CapturingLoggerProvider _logs = new();
    private DigestWorld? _world;

    public void Dispose()
    {
        _service.Dispose();
        _logs.Dispose();
    }

    private IHost Host() => TestHosts.BuildDigest(db.ConnectionString, null, builder =>
    {
        builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs);
        builder.Services.AddSingleton<TimeProvider>(_clock);
        _service.Register(builder.Services);
    });

    private static async Task<T> InScopeAsync<T>(IHost host, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>Passes until nothing is due, as the worker does.</summary>
    private static async Task RunAsync(IHost host)
    {
        for (var pass = 0; pass < 20; pass++)
        {
            if (!await InScopeAsync(host, s => s.GetRequiredService<PushRunner>().RunAsync(Ct)))
            {
                return;
            }
        }

        Assert.Fail("A device stays due after it was sent to.");
    }

    private static Task<PushPage> PageAsync(IHost host) =>
        InScopeAsync(host, s => s.GetRequiredService<PushDeviceStore>().PageAsync(Ct));

    /// <summary>Turned on an hour before the clock's now.</summary>
    private async Task<long> TurnOnAsync(IHost host, FakeBrowser browser)
    {
        var now = _clock.GetUtcNow();
        _clock.AdjustTime(now.AddHours(-1));
        var saved = await InScopeAsync(host, s => s.GetRequiredService<PushDeviceStore>().SaveAsync(
            new PushSubscription(browser.Endpoint, browser.P256dh, browser.Auth, "Chrome on macOS", "https://tokama.example.org"), Ct));
        _clock.AdjustTime(now);
        return saved!.Value.Id;
    }

    private async Task<DigestWorld> WorldAsync() =>
        _world ??= await DigestWorld.CreateAsync(db, interests: false, feeds: false, key: false);

    private async Task<long> DigestAsync(DateTimeOffset at, string? headline = "One thing to check tonight.")
    {
        var id = await NotificationHarness.OkAsync(await WorldAsync(), at, "A pick");
        await using var context = db.NewContext();
        await context.Digests.Where(d => d.Id == id).ExecuteUpdateAsync(d => d.SetProperty(x => x.Headline, headline), Ct);
        return id;
    }

    private async Task<PushDevice> DeviceAsync(long id)
    {
        await using var context = db.NewContext();
        return await context.PushDevices.AsNoTracking().SingleAsync(d => d.Id == id, Ct);
    }

    private static string Text(FakeBrowser browser, Pushed pushed, string member) =>
        browser.Read(pushed.Body).GetProperty("notification").GetProperty(member).GetString()!;

    [Fact]
    public async Task Each_device_gets_the_digest_once_and_can_read_it()
    {
        using var host = Host();
        using var phone = new FakeBrowser("phone");
        using var laptop = new FakeBrowser("laptop");
        await TurnOnAsync(host, phone);
        var laptopId = await TurnOnAsync(host, laptop);
        var digest = await DigestAsync(_now.AddMinutes(-10));

        await RunAsync(host);
        await RunAsync(host);
        using var restarted = Host();
        await RunAsync(restarted);

        Assert.Equal(
            [laptop.Endpoint, phone.Endpoint], _service.Requests.Select(r => r.Url).Order(StringComparer.Ordinal));
        var pushed = _service.Requests.Single(r => r.Url == phone.Endpoint);
        Assert.Equal(8030, phone.Read(pushed.Body).GetProperty("web_push").GetInt32());
        Assert.Equal("Your digest is ready", Text(phone, pushed, "title"));
        Assert.Equal("One thing to check tonight.", Text(phone, pushed, "body"));
        Assert.Equal("https://tokama.example.org/today", Text(phone, pushed, "navigate"));
        Assert.Equal($"digest-{digest}", Text(phone, pushed, "tag"));
        Assert.Equal($"digest-{digest}", pushed.Headers["Topic"]);
        Assert.Equal("aes128gcm", pushed.Headers["Content-Encoding"]);
        Assert.Equal(((23 * 60) - 10) * 60, int.Parse(pushed.Headers["TTL"], CultureInfo.InvariantCulture));

        var claims = FakePushService.Claims(pushed, (await PageAsync(host)).PublicKey);
        Assert.Equal("https://push.example.net", claims.GetProperty("aud").GetString());
        Assert.StartsWith("https://", claims.GetProperty("sub").GetString(), StringComparison.Ordinal);
        Assert.Equal(_now.AddHours(12).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
        Assert.Equal(_now, (await DeviceAsync(laptopId)).LastSentAt);

        // One token for one service: Apple refuses a sender that makes many.
        Assert.Single(_service.Requests.Select(r => r.Headers["Authorization"]).Distinct());
        Assert.DoesNotContain(_logs.Lines, line => line.Contains("push.example.net", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_device_that_fails_is_tried_again_later_and_less_often()
    {
        using var host = Host();
        using var good = new FakeBrowser("good");
        using var bad = new FakeBrowser("bad");
        await TurnOnAsync(host, good);
        var badId = await TurnOnAsync(host, bad);
        var finished = _now.AddMinutes(-1);
        await DigestAsync(finished);
        _service.Answer = p => FakePushService.Status(p.Url == bad.Endpoint ? HttpStatusCode.InternalServerError : HttpStatusCode.Created);

        await RunAsync(host);
        Assert.Equal(2, _service.Requests.Count);

        foreach (var minutes in (int[])[1, 5, 15, 60, 60])
        {
            var before = _service.Requests.Count;
            Assert.Equal(_clock.GetUtcNow().AddMinutes(minutes), (await DeviceAsync(badId)).NextAttemptAt);
            _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            await RunAsync(host);
            Assert.Equal(before, _service.Requests.Count);
            _clock.Advance(TimeSpan.FromSeconds(1));
            await RunAsync(host);
            Assert.Equal(before + 1, _service.Requests.Count);
        }

        Assert.All(_service.Requests.Skip(2), r => Assert.Equal(bad.Endpoint, r.Url));
        Assert.Equal("http_500", (await DeviceAsync(badId)).LastError);

        // The next try would be more than 23 hours after the digest: there is none.
        _clock.AdjustTime(finished.AddHours(22.5));
        await RunAsync(host);
        // The token of the first send has run out by now: a new one was made.
        var claims = FakePushService.Claims(_service.Requests[^1], (await PageAsync(host)).PublicKey);
        Assert.True(claims.GetProperty("exp").GetInt64() > _clock.GetUtcNow().ToUnixTimeSeconds());
        var device = await DeviceAsync(badId);
        Assert.Null(device.NextAttemptAt);
        Assert.Null(device.EndedAt);
    }

    [Theory]
    [InlineData(600, 600)]
    [InlineData(10, 60)]
    public async Task A_longer_Retry_After_wins(int asked, int waited)
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        var id = await TurnOnAsync(host, browser);
        await DigestAsync(_now);
        _service.Answer = async _ =>
        {
            var response = await FakePushService.Status(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(asked));
            return response;
        };

        await RunAsync(host);

        Assert.Equal(_now.AddSeconds(waited), (await DeviceAsync(id)).NextAttemptAt);
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(410, true)]
    [InlineData(400, false)]
    [InlineData(403, false)]
    [InlineData(413, false)]
    [InlineData(302, false)]
    public async Task A_refusal_is_not_tried_again(int status, bool stops)
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        var id = await TurnOnAsync(host, browser);
        await DigestAsync(_now);
        _service.Answer = _ => FakePushService.Status((HttpStatusCode)status);

        await RunAsync(host);
        _clock.Advance(TimeSpan.FromHours(2));
        await RunAsync(host);

        Assert.Single(_service.Requests);
        var device = await DeviceAsync(id);
        Assert.Equal(stops, device.EndedAt is not null);
        Assert.Equal($"http_{status}", device.LastError);

        // A device that has not stopped gets the next digest.
        _service.Answer = _ => FakePushService.Status(HttpStatusCode.Created);
        await DigestAsync(_clock.GetUtcNow());
        await RunAsync(host);
        Assert.Equal(stops ? 1 : 2, _service.Requests.Count);
    }

    [Fact]
    public async Task A_newer_digest_takes_the_place_of_one_that_waits()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        await TurnOnAsync(host, browser);
        await DigestAsync(_now.AddMinutes(-5), "The older.");
        _service.Answer = _ => throw new HttpRequestException("no network");
        await RunAsync(host);

        _service.Answer = _ => FakePushService.Status(HttpStatusCode.Created);
        var newer = await DigestAsync(_now, "The newer.");
        _clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(host);

        Assert.Equal(2, _service.Requests.Count);
        Assert.Equal("The newer.", Text(browser, _service.Requests[^1], "body"));
        Assert.Equal($"digest-{newer}", Text(browser, _service.Requests[^1], "tag"));
    }

    [Fact]
    public async Task A_digest_that_arrives_during_a_send_is_not_lost()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        await TurnOnAsync(host, browser);
        await DigestAsync(_now.AddMinutes(-5), "The older.");
        _service.Answer = async _ =>
        {
            _service.Answer = _ => FakePushService.Status(HttpStatusCode.Created);
            await DigestAsync(_now, "The newer.");
            await RunAsync(host);
            return await FakePushService.Status(HttpStatusCode.Created);
        };

        await RunAsync(host);
        await RunAsync(host);

        Assert.Equal(["The older.", "The newer."], _service.Requests.Select(r => Text(browser, r, "body")));
    }

    [Fact]
    public async Task A_send_that_lost_its_lease_writes_nothing()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        var id = await TurnOnAsync(host, browser);
        await DigestAsync(_now);
        var taken = _now.AddMinutes(5);
        _service.Answer = async _ =>
        {
            // Another worker has the row now.
            await using var context = db.NewContext();
            await context.PushDevices.ExecuteUpdateAsync(d => d.SetProperty(x => x.LockedUntil, taken), Ct);
            return await FakePushService.Status(HttpStatusCode.Gone);
        };

        await RunAsync(host);

        var device = await DeviceAsync(id);
        Assert.Equal(taken, device.LockedUntil);
        Assert.Null(device.EndedAt);
        Assert.Equal(0, device.Attempts);
    }

    [Fact]
    public async Task A_late_answer_that_it_is_gone_does_not_stop_a_device_that_was_turned_on_again()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        var id = await TurnOnAsync(host, browser);
        var before = await DeviceAsync(id);
        Task Stop(PushDevice device) => InScopeAsync(host, async s =>
        {
            await s.GetRequiredService<PushDeviceStore>().StopAsync(device, "http_410", Ct);
            return true;
        });
        await Stop(before);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await InScopeAsync(host, s => s.GetRequiredService<PushDeviceStore>().SaveAsync(
            new PushSubscription(browser.Endpoint, browser.P256dh, browser.Auth, before.Name, before.SiteAddress), Ct));

        await Stop(before);

        Assert.Null((await DeviceAsync(id)).EndedAt);
    }

    [Fact]
    public async Task Nothing_is_sent_for_what_is_not_news()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        await DigestAsync(_now.AddHours(-2));
        await TurnOnAsync(host, browser); // an hour ago, after that digest
        await RunAsync(host);
        Assert.Empty(_service.Requests);

        var world = await WorldAsync();
        await world.EarlierDigestAsync(_now.AddMinutes(-3)); // no picks
        await world.EarlierDigestAsync(_now.AddMinutes(-2), DigestStatus.Failed, "ai_error");
        await RunAsync(host);
        Assert.Empty(_service.Requests);

        await DigestAsync(_now.AddMinutes(-1));
        _clock.Advance(TimeSpan.FromHours(23));
        await RunAsync(host);
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task The_email_switch_does_not_stop_push()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        await TurnOnAsync(host, browser);
        await using (var context = db.NewContext())
        {
            context.NotificationSettings.Add(new NotificationSetting { DigestReady = false, UpdatedAt = _now });
            await context.SaveChangesAsync(Ct);
        }

        await DigestAsync(_now, headline: null);
        await RunAsync(host);

        Assert.Equal("Your picks are waiting.", Text(browser, Assert.Single(_service.Requests), "body"));
    }

    [Fact]
    public async Task A_private_key_that_cannot_be_read_is_replaced_and_the_devices_stop()
    {
        using var host = Host();
        using var browser = new FakeBrowser();
        var id = await TurnOnAsync(host, browser);
        var old = (await PageAsync(host)).PublicKey;
        await using (var context = db.NewContext())
        {
            await context.PushKeys.ExecuteUpdateAsync(k => k.SetProperty(x => x.PrivateKey, new byte[] { 1, 2, 3 }), Ct);
        }

        await DigestAsync(_now);
        await RunAsync(host);

        var page = await PageAsync(host);
        Assert.NotEqual(old, page.PublicKey);
        Assert.Empty(_service.Requests);
        Assert.True(Assert.Single(page.Devices).Stopped);
        Assert.Null((await DeviceAsync(id)).NextAttemptAt);
    }

    [Fact]
    public async Task Two_first_page_loads_at_once_end_with_one_key()
    {
        using var host = Host();
        using var held = new HeldProtector(host.Services.GetRequiredService<ISecretProtector>());

        Task<byte[]> Load() => Task.Run(
            () => InScopeAsync(host, s => new PushKeys(s.GetRequiredService<TokamaDbContext>(), held, _clock).PublicKeyAsync(Ct)),
            Ct);

        // Both have found no row and made a pair before either writes.
        var first = Load();
        var releaseFirst = await held.EnteredAsync();
        var second = Load();
        var releaseSecond = await held.EnteredAsync();
        releaseFirst.Set();
        var one = await first;
        releaseSecond.Set();
        var two = await second;

        Assert.Equal(one, two);
        await using var context = db.NewContext();
        Assert.Equal(one, (await context.PushKeys.SingleAsync(Ct)).PublicKey);
    }

    /// <summary>Holds each caller of <see cref="Protect"/> until its gate opens.</summary>
    private sealed class HeldProtector(ISecretProtector inner) : ISecretProtector, IDisposable
    {
        private readonly Channel<ManualResetEventSlim> _entered = Channel.CreateUnbounded<ManualResetEventSlim>();
        private readonly List<ManualResetEventSlim> _gates = [];

        public async Task<ManualResetEventSlim> EnteredAsync() =>
            await _entered.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        public byte[] Protect(string name, string secret)
        {
            var gate = new ManualResetEventSlim();
            lock (_gates)
            {
                _gates.Add(gate);
            }

            _entered.Writer.TryWrite(gate);
            Assert.True(gate.Wait(TimeSpan.FromSeconds(30), Ct));
            return inner.Protect(name, secret);
        }

        public string Unprotect(string name, byte[] stored) => inner.Unprotect(name, stored);

        public void Dispose() => _gates.ForEach(g => g.Dispose());
    }
}
