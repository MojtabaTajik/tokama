using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Notifications.Push;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Notifications;

/// <summary><c>/api/push/devices</c> on the real web host, with a stand-in for the push service.</summary>
public sealed class PushEndpointTests(TestDb db) : IClassFixture<TestDb>, IDisposable
{
    private const string _site = "https://tokama.example.org";

    private const string _chrome =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakePushService _service = new();
    private readonly FakeBrowser _browser = new();
    private TokamaWebFactory? _factory;

    private TokamaWebFactory Factory => _factory ??= new(db.ConnectionString, testServices: _service.Register);

    public void Dispose()
    {
        _factory?.Dispose();
        _service.Dispose();
        _browser.Dispose();
    }

    /// <summary>A signed-in client with the token and the headers that the page's script sends.</summary>
    private async Task<HttpClient> ClientAsync()
    {
        var client = Factory.CreateSignedInClient();
        var token = await SignInTestClient.AntiforgeryTokenAsync(client, "/today");
        client.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        client.DefaultRequestHeaders.Add("X-Requested-With", "tokama");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        client.DefaultRequestHeaders.Add("Origin", _site);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(_chrome);
        return client;
    }

    private static string Body(FakeBrowser browser, string? endpoint = null, string? p256dh = null, string? auth = null) =>
        JsonSerializer.Serialize(new
        {
            endpoint = endpoint ?? browser.Endpoint,
            p256dh = p256dh ?? Base64Url.EncodeToString(browser.P256dh),
            auth = auth ?? Base64Url.EncodeToString(browser.Auth),
            standalone = false,
        });

    private static async Task<HttpResponseMessage> AddAsync(HttpClient client, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.PostAsync("/api/push/devices", content, Ct);
    }

    private static Task<HttpResponseMessage> TestAsync(HttpClient client, long id) =>
        client.PostAsync($"/api/push/devices/{id}/test", null, Ct);

    private static async Task<long> IdAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetInt64();
        }
    }

    private static async Task<string?> TestSaidAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(Ct)).GetProperty("test").GetString();
        }
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(Ct)).GetProperty("detail").GetString()!;
        }
    }

    private static async Task StatusAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
        }
    }

    private async Task<List<PushDevice>> DevicesAsync()
    {
        await using var context = db.NewContext();
        return await context.PushDevices.AsNoTracking().OrderBy(d => d.Id).ToListAsync(Ct);
    }

    private async Task<PushPage> PageAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PushDeviceStore>().PageAsync(Ct);
    }

    [Fact]
    public async Task A_new_device_is_saved_and_gets_a_test_a_refresh_does_not()
    {
        var client = await ClientAsync();

        var id = await IdAsync(await AddAsync(client, Body(_browser)));
        var again = await IdAsync(await AddAsync(client, Body(_browser)));

        Assert.Equal(id, again);
        var device = Assert.Single(await DevicesAsync());
        Assert.Equal("Chrome on macOS", device.Name);
        var sent = Assert.Single(_service.Requests);
        var notification = _browser.Read(sent.Body).GetProperty("notification");
        Assert.Equal("Notifications are on", notification.GetProperty("title").GetString());
        Assert.Equal(_site + "/today", notification.GetProperty("navigate").GetString());
        Assert.Equal("test", sent.Headers["Topic"]);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_browser.Endpoint)));
        Assert.Equal(new PushDeviceRow(id, "Chrome on macOS", false, hash), Assert.Single((await PageAsync()).Devices));
    }

    // The proxy ends https and speaks http to the app under its own name, and may not say so: the browser's address
    // is in Origin.
    [Theory]
    [InlineData(null)]
    [InlineData("https")]
    public async Task Behind_a_proxy_the_notification_opens_the_address_the_browser_is_on(string? forwardedProto)
    {
        // Cookies by hand: the client's own jar would keep a Secure cookie from its http requests.
        var client = Factory.CreateClient(
            new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://tokama:8080"), HandleCookies = false });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        if (forwardedProto is not null)
        {
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedProto);
        }

        using (var page = await client.GetAsync("/today", Ct))
        {
            client.DefaultRequestHeaders.Add("Cookie", page.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
            client.DefaultRequestHeaders.Add("RequestVerificationToken", SignInTestClient.Token(await page.Content.ReadAsStringAsync(Ct)));
        }

        client.DefaultRequestHeaders.Add("X-Requested-With", "tokama");
        client.DefaultRequestHeaders.Add("Origin", _site);
        await IdAsync(await AddAsync(client, Body(_browser)));

        Assert.Equal(_site, Assert.Single(await DevicesAsync()).SiteAddress);
        var notification = _browser.Read(Assert.Single(_service.Requests).Body).GetProperty("notification");
        Assert.Equal(_site + "/today", notification.GetProperty("navigate").GetString());
    }

    [Fact]
    public async Task A_device_that_the_push_service_dropped_stops_and_turns_on_again()
    {
        var client = await ClientAsync();
        var id = await IdAsync(await AddAsync(client, Body(_browser)));

        _service.Answer = _ => FakePushService.Status(HttpStatusCode.Gone);
        var detail = await DetailAsync(await TestAsync(client, id), HttpStatusCode.Conflict);
        Assert.Contains("stopped", detail, StringComparison.Ordinal);
        Assert.True(Assert.Single((await PageAsync()).Devices).Stopped);
        await DetailAsync(await TestAsync(client, id), HttpStatusCode.Conflict);
        Assert.Equal(2, _service.Requests.Count);

        _service.Answer = _ => FakePushService.Status(HttpStatusCode.Created);
        Factory.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(id, await IdAsync(await AddAsync(client, Body(_browser))));

        var device = Assert.Single(await DevicesAsync());
        Assert.Null(device.EndedAt);
        Assert.Equal(Factory.Clock.GetUtcNow(), device.TurnedOnAt);
        Assert.Equal(3, _service.Requests.Count);
    }

    [Fact]
    public async Task A_test_says_whether_it_was_sent()
    {
        var client = await ClientAsync();
        var id = await IdAsync(await AddAsync(client, Body(_browser)));

        await StatusAsync(await TestAsync(client, id), HttpStatusCode.NoContent);
        // The reply to turning on says how its own test went; a refresh sends none.
        Assert.Null(await TestSaidAsync(await AddAsync(client, Body(_browser))));
        using var other = new FakeBrowser("two");
        Assert.Equal("sent", await TestSaidAsync(await AddAsync(client, Body(other))));
        _service.Answer = _ => FakePushService.Status(HttpStatusCode.InternalServerError);
        using var third = new FakeBrowser("three");
        Assert.Equal("failed", await TestSaidAsync(await AddAsync(client, Body(third))));
        _service.Answer = _ => FakePushService.Status(HttpStatusCode.Gone);
        using var fourth = new FakeBrowser("four");
        Assert.Equal("stopped", await TestSaidAsync(await AddAsync(client, Body(fourth))));
        _service.Answer = _ => FakePushService.Status(HttpStatusCode.InternalServerError);
        await DetailAsync(await TestAsync(client, id), HttpStatusCode.BadGateway);
        await DetailAsync(await TestAsync(client, id + 100), HttpStatusCode.NotFound);
        Assert.Null((await DevicesAsync()).Single(d => d.Id == id).EndedAt);
    }

    [Fact]
    public async Task A_device_is_removed_also_when_it_is_gone_already()
    {
        var client = await ClientAsync();
        var id = await IdAsync(await AddAsync(client, Body(_browser)));

        await StatusAsync(await client.DeleteAsync($"/api/push/devices/{id}", Ct), HttpStatusCode.NoContent);
        await StatusAsync(await client.DeleteAsync($"/api/push/devices/{id}", Ct), HttpStatusCode.NoContent);

        Assert.Empty(await DevicesAsync());
    }

    [Fact]
    public async Task An_eleventh_device_is_refused_and_the_ten_can_still_change()
    {
        var client = await ClientAsync();
        var browsers = Enumerable.Range(0, 11).Select(i => new FakeBrowser($"n{i}")).ToList();
        foreach (var browser in browsers.Take(10))
        {
            await IdAsync(await AddAsync(client, Body(browser)));
        }

        var detail = await DetailAsync(await AddAsync(client, Body(browsers[10])), HttpStatusCode.Conflict);

        Assert.Contains("10 devices", detail, StringComparison.Ordinal);
        await IdAsync(await AddAsync(client, Body(browsers[3])));
        Assert.Equal(10, (await DevicesAsync()).Count);
        Assert.Equal(10, _service.Requests.Count);
        browsers.ForEach(b => b.Dispose());
    }

    [Theory]
    [InlineData("http://push.example.net/send/1")]
    [InlineData("https://push.example.net:8443/send/1")]
    [InlineData("https://localhost/send/1")]
    [InlineData("https://127.0.0.1/send/1")]
    [InlineData("https://169.254.169.254/send/1")]
    [InlineData("https://[::1]/send/1")]
    [InlineData("https://intranet/send/1")]
    [InlineData("https://user:@push.example.net/send/1")]
    [InlineData("push.example.net/send/1")]
    public async Task An_address_that_is_not_a_public_https_one_is_refused(string endpoint)
    {
        var client = await ClientAsync();

        await StatusAsync(await AddAsync(client, Body(_browser, endpoint)), HttpStatusCode.BadRequest);

        Assert.Empty(await DevicesAsync());
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task Bad_keys_and_a_missing_or_plain_origin_are_refused()
    {
        var client = await ClientAsync();
        var off = _browser.P256dh.ToArray();
        off[^1] ^= 1;
        string[] bodies =
        [
            Body(_browser, p256dh: Base64Url.EncodeToString(off)),
            Body(_browser, p256dh: "not base64!"),
            Body(_browser, auth: Base64Url.EncodeToString(new byte[15])),
            Body(_browser, endpoint: "https://push.example.net/" + new string('a', 2048)),
            "{}",
        ];
        foreach (var body in bodies)
        {
            await StatusAsync(await AddAsync(client, body), HttpStatusCode.BadRequest);
        }

        foreach (var origin in (string?[])[null, "null", "http://tokama.example.org", _site + "/path"])
        {
            client.DefaultRequestHeaders.Remove("Origin");
            if (origin is not null)
            {
                client.DefaultRequestHeaders.Add("Origin", origin);
            }

            await StatusAsync(await AddAsync(client, Body(_browser)), HttpStatusCode.BadRequest);
        }

        Assert.Empty(await DevicesAsync());
    }

    [Theory]
    [InlineData("X-Requested-With", null)]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("RequestVerificationToken", null)]
    public async Task A_request_that_is_not_the_pages_own_is_refused(string header, string? value)
    {
        var client = await ClientAsync();
        var id = await IdAsync(await AddAsync(client, Body(_browser)));
        client.DefaultRequestHeaders.Remove(header);
        if (value is not null)
        {
            client.DefaultRequestHeaders.Add(header, value);
        }

        await StatusAsync(await AddAsync(client, Body(_browser)), HttpStatusCode.BadRequest);
        await StatusAsync(await TestAsync(client, id), HttpStatusCode.BadRequest);
        await StatusAsync(await client.DeleteAsync($"/api/push/devices/{id}", Ct), HttpStatusCode.BadRequest);

        Assert.Single(await DevicesAsync());
        Assert.Single(_service.Requests);
    }

    // The limit is Kestrel's: the in-memory test server has no body limit, so the routes are asked what they carry.
    [Fact]
    public async Task Signed_out_gets_nothing_and_each_route_takes_4_KB()
    {
        using var signedOut = Factory.CreateClient();
        await StatusAsync(await AddAsync(signedOut, Body(_browser)), HttpStatusCode.Unauthorized);

        var routes = Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/push/", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(3, routes.Count);
        Assert.All(routes, r => Assert.Equal(4096, r.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize));
    }
}
