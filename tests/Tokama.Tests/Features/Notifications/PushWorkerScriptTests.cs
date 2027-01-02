using System.Text.Json;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Notifications;

/// <summary>
/// The real service worker in Chromium, with a push that the browser's own debugging protocol delivers: no push service
/// is reached. On plain http at localhost, as Chromium registers no worker behind a certificate made for a test.
/// </summary>
public sealed class PushWorkerScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    [Fact]
    public async Task A_push_shows_the_digests_notification()
    {
        await using var session = await browser.OpenPlainHttpAsync(db.ConnectionString, "localhost", "Europe/Berlin", channel: "chromium");
        var page = session.Page;
        await session.Context.GrantPermissionsAsync(["notifications"]);
        await page.GotoAsync("/signin");
        var protocol = await session.Context.NewCDPSessionAsync(page);
        var registrationId = new TaskCompletionSource<string>();
        protocol.Event("ServiceWorker.workerRegistrationUpdated").OnEvent += (_, e) =>
        {
            foreach (var registration in e!.Value.GetProperty("registrations").EnumerateArray())
            {
                registrationId.TrySetResult(registration.GetProperty("registrationId").GetString()!);
            }
        };
        await protocol.SendAsync("ServiceWorker.enable");
        await page.EvaluateAsync("""
            async () => {
              const registration = await navigator.serviceWorker.register('/_content/Tokama/features/notifications/push-worker.js');
              const worker = registration.installing ?? registration.waiting ?? registration.active;
              await new Promise((resolve) => worker.state === 'activated' ? resolve() : worker.addEventListener('statechange', () => worker.state === 'activated' && resolve()));
              window.registration = registration;
            }
            """);

        await protocol.SendAsync("ServiceWorker.deliverPushMessage", new Dictionary<string, object>
        {
            ["origin"] = new Uri(page.Url).GetLeftPart(UriPartial.Authority),
            ["registrationId"] = await registrationId.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
            ["data"] = JsonSerializer.Serialize(new
            {
                web_push = 8030,
                notification = new { title = "Your digest is ready", body = "A recall to check before tonight.", navigate = "https://tokama.example/today", tag = "digest-7" },
            }),
        });

        // The worker shows it after the delivery has returned.
        var shown = await page.EvaluateAsync<string?>("""
            async () => {
              for (let tries = 0; tries < 100; tries++) {
                const [one] = await window.registration.getNotifications();
                if (one) return [one.title, one.body, one.tag, one.data].join('|');
                await new Promise((resolve) => setTimeout(resolve, 100));
              }
              return null;
            }
            """);
        Assert.Equal("Your digest is ready|A recall to check before tonight.|digest-7|https://tokama.example/today", shown);
    }
}
