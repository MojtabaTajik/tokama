using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Tokama.Shared.Auth;
using Tokama.Shared.Web;

namespace Tokama.Features.Feedback;

/// <summary><c>POST /api/feedback</c>, called by <c>feedback.js</c>.</summary>
internal static class FeedbackEndpoint
{
    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/api/feedback", HandleAsync).RequireAntiforgery().WithMetadata(new RequestSizeLimitAttribute(1024));

    private static async Task<IResult> HandleAsync(
        FeedbackRequest body, HttpContext context, FeedbackStore store, CancellationToken ct)
    {
        // No comparison of Origin with the request's own address: behind a TLS proxy the two differ.
        var request = context.Request;
        if (request.Headers["X-Requested-With"] != "tokama" || CrossSite.FromAnotherSite(request))
        {
            return Bad();
        }

        FeedbackResult result;
        if (body.ForPick() is { } pick)
        {
            result = await store.PickAsync(pick.PickId, pick.Action, pick.Reason, ct);
        }
        else if (body.ForMiss() is { } miss)
        {
            result = await store.MissAsync(miss.DigestId, miss.ItemId, miss.Action, ct);
        }
        else
        {
            return Bad();
        }

        return result switch
        {
            FeedbackResult.Saved => Results.NoContent(),
            FeedbackResult.NotFound => Results.NotFound(),
            _ => Bad(),
        };
    }

    private static IResult Bad() => Results.BadRequest();
}
