using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Notifications;

/// <summary>
/// The script of the card "On this device", in a browser whose push is a stand-in: no push service is reached, and the
/// calls to Tokama's push routes are answered by the test, in all but one, which runs them against a stand-in service.
/// </summary>
public sealed class PushScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>, IAsyncLifetime
{
    private const string _mine = "https://push.example.com/this-browser";
    private const string _other = "https://push.example.com/the-phone";
    private readonly List<string> _calls = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var context = db.NewContext();
        await context.PushDevices.ExecuteDeleteAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Turning_it_on_sends_the_subscription_and_says_that_a_test_is_coming()
    {
        await using var session = await OpenAsync(new PushStub(Permission: "default"));
        var page = session.Page;

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "On. A test notification is on its way to this device.");
        await SeesAsync(page, "Send a test");
        // This device alone: the chip says it all.
        Assert.False(await page.GetByText("Devices that get it").IsVisibleAsync());
        // The press sends it, and the page that loads again sends it once more.
        var post = _calls.First(c => c.StartsWith("POST /api/push/devices {", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(post[post.IndexOf('{', StringComparison.Ordinal)..]);
        Assert.Equal("p256dh-of-the-browser", body.RootElement.GetProperty("p256dh").GetString());
        Assert.Equal("auth-of-the-browser", body.RootElement.GetProperty("auth").GetString());
        Assert.False(body.RootElement.GetProperty("standalone").GetBoolean());
    }

    [Fact]
    public async Task On_a_test_and_off_work_against_Tokamas_own_routes()
    {
        using var service = new FakePushService();
        using var phone = new FakeBrowser();
        await using var session = await OpenRealAsync(service, new PushStub(Permission: "default"), phone: phone);
        var page = session.Page;

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();
        await SeesAsync(page, "On. A test notification is on its way to this device.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Send a test" }).ClickAsync();
        await SeesAsync(page, "A test notification is on its way to this device.");

        Assert.Equal(2, service.Requests.Count);
        var message = phone.Read(service.Requests[^1].Body).GetProperty("notification");
        Assert.Equal("Notifications are on", message.GetProperty("title").GetString());
        Assert.Equal(new Uri(page.Url).GetLeftPart(UriPartial.Authority) + "/today", message.GetProperty("navigate").GetString());

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn off" }).ClickAsync();
        await SeesAsync(page, "Turn on");
        await using var context = db.NewContext();
        Assert.Empty(await context.PushDevices.ToListAsync(Ct));
    }

    // A real page on plain http: localhost is a secure context there, so only the address says that push can't be.
    [Fact]
    public async Task Plain_http_on_localhost_says_that_https_is_needed()
    {
        await using var session = await browser.OpenPlainHttpAsync(db.ConnectionString, "localhost", "Europe/Berlin", signedIn: true);
        var page = session.Page;

        await page.GotoAsync("/settings/notifications");

        Assert.True(await page.EvaluateAsync<bool>("() => window.isSecureContext"));
        await SeesAsync(page, "Notifications need https");
        Assert.False(await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).IsVisibleAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "On. The test could not be sent. Try again later.")]
    [InlineData(HttpStatusCode.Gone, "This device stopped getting notifications.")]
    public async Task A_first_test_that_did_not_go_out_is_not_said_to_be_on_its_way(HttpStatusCode answer, string says)
    {
        using var service = new FakePushService { Answer = _ => FakePushService.Status(answer) };
        await using var session = await OpenRealAsync(service, new PushStub(Permission: "default"));
        var page = session.Page;

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, says);
        Assert.False(await page.GetByText("A test notification is on its way").First.IsVisibleAsync());
        Assert.Equal(answer == HttpStatusCode.Gone, await page.GetByText("The test could not be sent").IsHiddenAsync());
    }

    // The tenth place is taken by this browser's own row, which no longer gets anything.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_every_place_taken_turning_on_again_replaces_this_browsers_dead_row(bool stopped)
    {
        for (var i = 0; i < 9; i++)
        {
            await AddAsync($"https://push.example.com/other-{i}", "Firefox on Linux");
        }

        // Stopped: Tokama knows it. Not stopped: the browser dropped the subscription, and only the kept id names it.
        var old = await AddAsync(_mine, "Chrome on macOS", stopped);
        using var service = new FakePushService();
        await using var session = await OpenRealAsync(
            service,
            new PushStub(Endpoint: stopped ? _mine : null),
            stopped ? "" : $"localStorage.setItem('tokama.push-device', '{old}');");
        var page = session.Page;

        await SeesAsync(page, "This device stopped getting notifications.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "On. A test notification is on its way to this device.");
        await using var context = db.NewContext();
        Assert.Equal(10, await context.PushDevices.CountAsync(Ct));
        Assert.False(await context.PushDevices.AnyAsync(d => d.Id == old, Ct));
    }

    [Fact]
    public async Task A_refused_question_leads_to_how_to_allow_it_and_sends_nothing()
    {
        await using var session = await OpenAsync(new PushStub(Permission: "default", Answer: "denied"));
        var page = session.Page;

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "Your browser blocks notifications");
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_subscription_for_another_key_is_dropped_and_turning_it_on_replaces_the_old_row()
    {
        var old = await AddAsync(_mine, "Chrome on macOS");
        await using var session = await OpenAsync(new PushStub(Endpoint: _mine, OtherKey: true));
        var page = session.Page;

        await SeesAsync(page, "This device stopped getting notifications.");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => JSON.parse(localStorage.getItem('stub')).dropped"));
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "On. A test notification is on its way to this device.");
        Assert.Contains($"DELETE /api/push/devices/{old}", _calls);
    }

    [Fact]
    public async Task A_subscription_that_the_browser_dropped_is_said_on_the_device_that_had_it()
    {
        var old = await AddAsync(_mine, "Chrome on macOS");
        await using var session = await OpenAsync(new PushStub(), without: $"localStorage.setItem('tokama.push-device', '{old}')");

        await SeesAsync(session.Page, "This device stopped getting notifications.");
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_stopped_device_is_not_sent_again_until_it_is_turned_on_which_replaces_its_row()
    {
        var old = await AddAsync(_mine, "Chrome on macOS", stopped: true);
        await using var session = await OpenAsync(new PushStub(Endpoint: _mine));
        var page = session.Page;

        await SeesAsync(page, "This device stopped getting notifications.");
        Assert.Empty(_calls);
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "On. A test notification is on its way to this device.");
        Assert.Contains($"DELETE /api/push/devices/{old}", _calls);
        Assert.DoesNotContain(_calls, c => c.StartsWith("POST", StringComparison.Ordinal) && c.Contains(_mine, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_device_that_was_removed_elsewhere_stays_removed()
    {
        await using var session = await OpenAsync(new PushStub(Endpoint: _mine));

        await SeesAsync(session.Page, "Turn on");
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task With_another_device_the_list_shows_both_and_removes_it()
    {
        await AddAsync(_mine, "Chrome on macOS");
        var phone = await AddAsync(_other, "Tokama on iPhone", stopped: true);
        await using var session = await OpenAsync(new PushStub(Endpoint: _mine));
        var page = session.Page;

        await SeesAsync(page, "Devices that get it");
        await SeesAsync(page, "This device");
        await SeesAsync(page, "Stopped. Open Tokama on that device and turn it on again.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove Tokama on iPhone" }).ClickAsync();

        await page.GetByText("Devices that get it").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        Assert.Contains($"DELETE /api/push/devices/{phone}", _calls);
        // On open, the row of this browser was sent again.
        Assert.Contains(_calls, c => c.StartsWith("POST", StringComparison.Ordinal) && c.Contains(_mine, StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_Tokama_refuses_is_said_and_the_new_subscription_is_given_up()
    {
        await using var session = await OpenAsync(new PushStub(), refusal: "Tokama already sends to 10 devices. Remove one first.");
        var page = session.Page;

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "Tokama already sends to 10 devices. Remove one first.");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => JSON.parse(localStorage.getItem('stub')).dropped"));
    }

    [Fact]
    public async Task After_a_mail_form_that_failed_turning_it_on_does_not_send_the_form_again()
    {
        await using var session = await OpenAsync(new PushStub(Permission: "default"));
        var page = session.Page;
        var posts = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.IsNavigationRequest)
            {
                posts.Add(request.Method);
            }
        };
        await page.GotoAsync("/settings/notifications?with=other");
        // Nothing listens on this port, so the page comes back from the post with the reason.
        await page.Locator("input[name=host]").FillAsync("127.0.0.1");
        await page.Locator("input[name=port]").FillAsync("1");
        await page.Locator("input[name=from]").FillAsync("tokama@example.com");
        await page.Locator("input[name=to]").FillAsync("owner@example.com");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save and send a test email" }).ClickAsync();
        await page.GetByText("The test email wasn’t sent").WaitForAsync();
        posts.Clear();

        await page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();

        await SeesAsync(page, "On. A test notification is on its way to this device.");
        Assert.Equal(["GET"], posts);
    }

    [Fact]
    public async Task Choosing_a_mail_account_lands_on_the_email_part_below_the_card()
    {
        await using var session = await OpenAsync(new PushStub(Permission: "default"));
        var page = session.Page;
        await page.SetViewportSizeAsync(375, 500);

        await page.GetByRole(AriaRole.Button, new() { Name = "Gmail" }).ClickAsync();

        // The address first: the card of the page before this one is visible too.
        await page.WaitForURLAsync("**/settings/notifications?with=gmail#email");
        await page.Locator("[data-push]:not([hidden])").WaitForAsync();
        Assert.InRange(await page.EvaluateAsync<double>("() => document.getElementById('email').getBoundingClientRect().top"), -1, 20);
    }

    [Theory]
    [InlineData("delete window.PushManager", "This browser can’t show notifications from Tokama.")]
    [InlineData("Object.defineProperty(navigator, 'standalone', { value: false }); Object.defineProperty(navigator, 'maxTouchPoints', { value: 5 })", "add Tokama to your Home Screen first")]
    public async Task A_browser_that_can_not_have_it_says_why(string without, string says)
    {
        await using var session = await OpenAsync(new PushStub(), without: without);

        await SeesAsync(session.Page, says);
        Assert.False(await session.Page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).IsVisibleAsync());
    }

    /// <summary>The page against Tokama's own routes, with a stand-in for the push service.</summary>
    private async Task<BrowserSession> OpenRealAsync(
        FakePushService service, PushStub stub, string also = "", FakeBrowser? phone = null)
    {
        using var made = phone is null ? new FakeBrowser() : null;
        var keys = phone ?? made!;
        var session = await browser.OpenAsync(db.ConnectionString, service.Register);
        await session.Page.AddInitScriptAsync(
            (stub with { P256dh = Base64Url.EncodeToString(keys.P256dh), Auth = Base64Url.EncodeToString(keys.Auth) }).Script() + also);
        await session.Page.GotoAsync("/settings/notifications");
        return session;
    }

    private static Task SeesAsync(IPage page, string text) =>
        page.Locator("[data-push]").GetByText(text).Filter(new() { Visible = true }).First.WaitForAsync();

    private async Task<long> AddAsync(string endpoint, string name, bool stopped = false)
    {
        await using var context = db.NewContext();
        var device = new PushDevice
        {
            Endpoint = endpoint,
            P256dh = RandomNumberGenerator.GetBytes(65),
            Auth = RandomNumberGenerator.GetBytes(16),
            Name = name,
            SiteAddress = "https://tokama.example",
            CreatedAt = TestNames.Now,
            EndedAt = stopped ? TestNames.Now : null,
        };
        context.PushDevices.Add(device);
        await context.SaveChangesAsync(Ct);
        return device.Id;
    }

    /// <summary>The notifications page with the stand-in. A POST adds the row, as Tokama would.</summary>
    private async Task<BrowserSession> OpenAsync(PushStub stub, string? refusal = null, string without = "")
    {
        var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.AddInitScriptAsync(stub.Script() + without);
        await page.RouteAsync("**/api/push/devices**", async route =>
        {
            var request = route.Request;
            _calls.Add($"{request.Method} {new Uri(request.Url).AbsolutePath} {request.PostData}".TrimEnd());
            if (request.Method != "POST")
            {
                await using var context = db.NewContext();
                var id = long.Parse(request.Url.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
                await context.PushDevices.Where(d => d.Id == id).ExecuteDeleteAsync(Ct);
                await route.FulfillAsync(new() { Status = 204 });
                return;
            }

            if (refusal is not null)
            {
                await route.FulfillAsync(new() { Status = 409, ContentType = "application/problem+json", Body = JsonSerializer.Serialize(new { detail = refusal }) });
                return;
            }

            using var body = JsonDocument.Parse(request.PostData!);
            var endpoint = body.RootElement.GetProperty("endpoint").GetString()!;
            await using var rows = db.NewContext();
            var known = await rows.PushDevices.Where(d => d.Endpoint == endpoint).Select(d => (long?)d.Id).SingleOrDefaultAsync(Ct);
            await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(new { id = known ?? await AddAsync(endpoint, "Chrome on macOS"), test = known is null ? "sent" : null }) });
        });
        await page.GotoAsync("/settings/notifications");
        return session;
    }
}
