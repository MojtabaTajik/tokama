using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Saves.Episodes;
using Tokama.Shared.Auth;

namespace Tokama.Features.Saves;

/// <summary>
/// <c>POST /api/saves</c>, <c>POST /api/saves/episodes</c>, <c>DELETE /api/saves/{id}</c>, and <c>POST</c> and <c>DELETE /api/saves/connection</c>, called
/// by the extension. A token can add, undo what it just added, say which browser it is in and remove itself; no response
/// carries a save's content. A token that never connected can only connect, which gives the extension the token to keep.
/// <para>
/// Extensions of other versions call this. Change it only by adding: a new route, a new field of a request that may be
/// absent, a new field of an answer. Each side ignores what it does not know. <see cref="Shared.Web.ApiLevel"/> goes up
/// only for a breaking change, and the two connection routes never get one: they are how an old extension learns the
/// level.
/// </para>
/// </summary>
internal static class SaveEndpoints
{
    private const int _bodyLimit = 1024 * 1024;
    private const int _connectionBodyLimit = 1024;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // No RequireAntiforgery, on purpose: the policy takes the Authorization header only and never the session cookie,
        // so there is no ambient credential for another site to ride. No CORS either: no web page may call this.
        var saves = endpoints.MapGroup("/api/saves")
            .RequireAuthorization(AuthPolicies.ExtensionToken)
            .RequireRateLimiting(SavesFeature.AddressPolicy);
        saves.MapPost("", PostAsync).WithMetadata(new RequestSizeLimitAttribute(_bodyLimit)).AddEndpointFilter(ConnectedOnlyAsync);
        saves.MapPost("/episodes", PostEpisodeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(_bodyLimit)).AddEndpointFilter(ConnectedOnlyAsync);
        saves.MapDelete("/{id:long}", DeleteAsync).AddEndpointFilter(ConnectedOnlyAsync);
        saves.MapPost("/connection", ConnectionAsync).WithMetadata(new RequestSizeLimitAttribute(_connectionBodyLimit));
        saves.MapDelete("/connection", DisconnectAsync).AddEndpointFilter(ConnectedOnlyAsync);
    }

    private static async ValueTask<object?> ConnectedOnlyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.RequestServices.GetRequiredService<ExtensionTokens>().SignedInUnused
            ? Results.Unauthorized()
            : await next(context);

    private static async Task<IResult> PostAsync(
        SaveRequest body, SaveStore store, CancellationToken ct)
    {
        if (SaveContent.From(body) is not { } content)
        {
            return Results.BadRequest();
        }

        return await SaveAsync(content, store, ct);
    }

    private static async Task<IResult> PostEpisodeAsync(
        EpisodeRequest body, SaveStore store, EpisodeTranscripts transcripts, CancellationToken ct)
    {
        if (SaveContent.Episode(body, body.Segments ?? []) is not { } content)
        {
            return Results.BadRequest();
        }

        // Before anything is fetched: nobody waits for a transcript that is saved already.
        if (await store.FindAsync(content.CanonicalUrl, ct) is { } saved)
        {
            return Results.Json(new SaveReply(saved, "already_saved"));
        }

        if (body.Segments is null)
        {
            var ready = await transcripts.FindAsync(body, ct);
            content = SaveContent.Episode(body, ready)!;
            // Nothing is stored, and it counts as no save.
            if (content.Text is null)
            {
                return Results.Json(new LookupReply("no_transcript"));
            }
        }

        return await SaveAsync(content, store, ct);
    }

    private static async Task<IResult> SaveAsync(SaveContent content, SaveStore store, CancellationToken ct)
    {
        var (id, added) = await store.AddAsync(content, ct);
        return added
            ? Results.Json(new SaveReply(id, "saved"), statusCode: StatusCodes.Status201Created)
            : Results.Json(new SaveReply(id, "already_saved"));
    }

    private static async Task<IResult> DeleteAsync(long id, SaveStore store, CancellationToken ct) =>
        await store.UndoAsync(id, ct) ? Results.NoContent() : Results.NotFound();

    // On Connect. Not a save: last_used_at stays the time of the last save.
    private static async Task<IResult> ConnectionAsync(ConnectionRequest body, ExtensionTokens tokens, CancellationToken ct)
    {
        var (refused, token) = await tokens.ConnectAsync(BrowserNames.Browser(body.Browser), BrowserNames.System(body.System), ct);
        return refused ? Results.Unauthorized() : token is null ? Results.NoContent() : Results.Json(new ConnectionReply(token));
    }

    // A browser that got a new code removes the old one with the old one: a code names no other row than its own.
    private static async Task<IResult> DisconnectAsync(ExtensionTokens tokens, CancellationToken ct)
    {
        await tokens.RemoveSignedInAsync(ct);
        return Results.NoContent();
    }

    private sealed record ConnectionRequest(string? Browser, string? System);

    private sealed record ConnectionReply(string Code);

    private sealed record SaveReply(long Id, string State);

    private sealed record LookupReply(string State);
}
