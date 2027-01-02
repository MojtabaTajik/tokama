using System.Buffers.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Tokama.Shared.Auth;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.SafeHttp;
using Tokama.Shared.Web;

namespace Tokama.Features.Notifications.Push;

/// <summary>The body of <c>POST /api/push/devices</c>: the browser's subscription.</summary>
/// <param name="Endpoint">The subscription's address, as the browser gives it.</param>
/// <param name="P256dh">The browser's public key, base64url.</param>
/// <param name="Auth">The browser's secret, base64url.</param>
/// <param name="Standalone">The page was opened from the home screen.</param>
internal sealed record PushDeviceRequest(string? Endpoint, string? P256dh, string? Auth, bool Standalone = false);

/// <param name="Test">How the test of a device that was turned on went: sent, failed, or stopped. Null when none was due.</param>
internal sealed record PushDeviceReply(long Id, string? Test);

/// <summary><c>/api/push/devices</c>, called by the script of the notifications page.</summary>
internal static class PushEndpoints
{
    private const int _maxBodyBytes = 4 * 1024;
    private const int _maxEndpointChars = 2048;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var devices = endpoints.MapGroup("/api/push/devices").WithMetadata(new RequestSizeLimitAttribute(_maxBodyBytes));
        OwnPageOnly(devices.MapPost("", Add));
        OwnPageOnly(devices.MapPost("/{id:long}/test", Test));
        OwnPageOnly(devices.MapDelete("/{id:long}", Remove));
    }

    // The token first: filters run in the order they are added.
    private static void OwnPageOnly(RouteHandlerBuilder route) =>
        route.RequireAntiforgery().AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            return request.Headers["X-Requested-With"] != "tokama" || CrossSite.FromAnotherSite(request)
                ? Results.BadRequest()
                : await next(context);
        });

    private static async Task<IResult> Add(
        PushDeviceRequest body, HttpContext context, PushDeviceStore store, PushSender sender, CancellationToken ct)
    {
        var headers = context.Request.Headers;
        if (Site(headers.Origin.ToString()) is not { } site || Endpoint(body.Endpoint) is not { } endpoint
            || Bytes(body.P256dh) is not { } key || !WebPushCrypto.IsPoint(key)
            || Bytes(body.Auth) is not { Length: WebPushCrypto.AuthBytes } auth)
        {
            return Results.BadRequest();
        }

        var name = PushDeviceNames.Of(headers.UserAgent.ToString(), body.Standalone);
        if (await store.SaveAsync(new PushSubscription(endpoint, key, auth, name, site), ct) is not { } saved)
        {
            return Problem(
                StatusCodes.Status409Conflict,
                $"{PushDeviceStore.MaxDevices} devices get notifications already. Remove one first.");
        }

        // The device is saved whatever the test does: "Send a test" tries again.
        string? test = null;
        if (saved.TurnedOn && await store.FindAsync(saved.Id, ct) is { } device)
        {
            test = await TestAsync(device, store, sender, ct) switch
            {
                PushOutcome.Sent => "sent",
                PushOutcome.Gone => "stopped",
                _ => "failed",
            };
        }

        return Results.Ok(new PushDeviceReply(saved.Id, test));
    }

    private static async Task<IResult> Test(long id, PushDeviceStore store, PushSender sender, CancellationToken ct)
    {
        if (await store.FindAsync(id, ct) is not { } device)
        {
            return Problem(StatusCodes.Status404NotFound, "This device is not in the list.");
        }

        var outcome = device.EndedAt is null ? await TestAsync(device, store, sender, ct) : PushOutcome.Gone;
        return outcome switch
        {
            PushOutcome.Sent => Results.NoContent(),
            PushOutcome.Gone => Problem(
                StatusCodes.Status409Conflict, "This device has stopped. Turn notifications on there again."),
            _ => Problem(StatusCodes.Status502BadGateway, "The test could not be sent. Try again later."),
        };
    }

    private static async Task<IResult> Remove(long id, PushDeviceStore store, CancellationToken ct)
    {
        await store.RemoveAsync(id, ct);
        return Results.NoContent();
    }

    private static async Task<PushOutcome> TestAsync(
        PushDevice device, PushDeviceStore store, PushSender sender, CancellationToken ct)
    {
        var message = new PushMessage("Notifications are on", "This device gets one when your digest is ready.", "test");
        var result = await sender.SendAsync(device, message, TimeSpan.FromHours(1), ct);
        if (result.Outcome == PushOutcome.Gone)
        {
            await store.StopAsync(device, result.Error, ct);
        }

        return result.Outcome;
    }

    private static IResult Problem(int status, string detail) => Results.Problem(detail: detail, statusCode: status);

    // The address the browser shows, as the browser says it: behind a proxy the request's own can differ. A page
    // cannot set Origin, and the group's filter has refused other sites. Push works on https only.
    private static string? Site(string origin) =>
        origin.Length <= 300 && Uri.TryCreate(origin, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            && url.GetLeftPart(UriPartial.Authority) == origin
            ? origin
            : null;

    // Kept as the browser gave it: the page finds its own row by the hash of this text.
    private static string? Endpoint(string? sent) =>
        sent is { Length: <= _maxEndpointChars } && Uri.TryCreate(sent, UriKind.Absolute, out var url)
            && SafeHttpClient.MayPostTo(url)
            ? sent
            : null;

    private static byte[]? Bytes(string? sent)
    {
        if (sent is null || !Base64Url.IsValid(sent))
        {
            return null;
        }

        return Base64Url.DecodeFromChars(sent);
    }
}
