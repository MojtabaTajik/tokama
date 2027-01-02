using System.Text.Json;

namespace Tokama.Tests.Infrastructure;

/// <summary>
/// A stand-in for a browser's web push, as an init script of a page: headless Chromium refuses notifications and has no
/// push service, and no test may reach one.
/// </summary>
/// <param name="Permission">What the browser has when the page opens.</param>
/// <param name="Answer">What the reader answers when asked.</param>
/// <param name="Endpoint">The subscription the browser already has, or none.</param>
/// <param name="OtherKey">The subscription was made for another key pair than the page's.</param>
internal sealed record PushStub(string Permission = "granted", string Answer = "granted", string? Endpoint = null, bool OtherKey = false)
{
    /// <summary>The keys the subscription names: base64url, and only real ones get past Tokama.</summary>
    public string P256dh { get; init; } = "p256dh-of-the-browser";

    public string Auth { get; init; } = "auth-of-the-browser";

    // The state is kept in localStorage, so that it outlives the reload that follows a change.
    public string Script() => $$"""
        if (!localStorage.getItem('stub')) {
          localStorage.setItem('stub', JSON.stringify({{JsonSerializer.Serialize(new { permission = Permission, answer = Answer, endpoint = Endpoint, otherKey = OtherKey, made = 0, dropped = 0 })}}));
        }
        const read = () => JSON.parse(localStorage.getItem('stub'));
        const write = (change) => localStorage.setItem('stub', JSON.stringify({ ...read(), ...change }));
        const pageKey = () => Uint8Array.from(atob(document.querySelector('[data-push]').dataset.key.replaceAll('-', '+').replaceAll('_', '/')), (c) => c.charCodeAt(0));
        const subscription = () => read().endpoint && {
          endpoint: read().endpoint,
          options: { applicationServerKey: (read().otherKey ? new Uint8Array(65) : pageKey()).buffer },
          toJSON: () => ({ endpoint: read().endpoint, keys: { p256dh: '{{P256dh}}', auth: '{{Auth}}' } }),
          unsubscribe: async () => { write({ endpoint: null, otherKey: false, dropped: read().dropped + 1 }); return true; },
        };
        const registration = {
          active: {},
          pushManager: {
            getSubscription: async () => subscription(),
            subscribe: async () => {
              write({ endpoint: `https://push.example.com/made-${read().made}`, made: read().made + 1 });
              return subscription();
            },
          },
        };
        Object.defineProperty(navigator, 'serviceWorker', { value: { register: async () => registration } });
        window.PushManager = function () {};
        window.Notification = {
          get permission() { return read().permission; },
          requestPermission: async () => { write({ permission: read().answer }); return read().answer; },
        };

        """;
}
