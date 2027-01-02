using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Tokama.Shared.Auth;
using Tokama.Shared.Web;

namespace Tokama.Features.Notifications.Push;

/// <summary>The body of <c>POST /api/push/devices</c>: the browser's subscription.</summary>
/// <param name="Endpoint">The subscription's address, as the browser gives it.</param>
/// <param name="P256dh">The browser's public key, base64url.</param>
/// <param name="Auth">The browser's secret, base64url.</param>
/// <param name="Standalone">The page was opened from the home screen.</param>
internal sealed record PushDeviceRequest(string? Endpoint, string? P256dh, string? Auth, bool Standalone = false);

internal sealed record PushDeviceReply(long Id);

/// <summary><c>/api/push/devices</c>, called by the script of the notifications page.</summary>
internal static class PushEndpoints
{
    private const int _maxBodyBytes = 4 * 1024;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var devices = endpoints.MapGroup("/api/push/devices")
            .AddEndpointFilter(async (context, next) =>
            {
                var request = context.HttpContext.Request;
                return request.Headers["X-Requested-With"] != "tokama" || CrossSite.FromAnotherSite(request)
                    ? Results.BadRequest()
                    : await next(context);
            })
            .WithMetadata(new RequestSizeLimitAttribute(_maxBodyBytes));
        devices.MapPost("", Add).RequireAntiforgery();
        devices.MapPost("/{id:long}/test", Test).RequireAntiforgery();
        devices.MapDelete("/{id:long}", Remove).RequireAntiforgery();
    }

    private static IResult Add(PushDeviceRequest body) => Results.StatusCode(StatusCodes.Status501NotImplemented);

    private static IResult Test(long id) => Results.StatusCode(StatusCodes.Status501NotImplemented);

    private static IResult Remove(long id) => Results.StatusCode(StatusCodes.Status501NotImplemented);
}
