using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Auth;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Web;

namespace Tokama.Features.Digests.RunNow;

/// <summary>
/// <c>POST /digests/run-now</c>: asks for a run of the schedule now. It is a form post, so
/// an outcome is a 303 to a page that can show it, but a press that comes too soon after the page was drawn is a 204.
/// </summary>
internal static class RunNowEndpoint
{
    private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(10);

    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/digests/run-now", HandleAsync).RequireAntiforgery();

    private static async Task<IResult> HandleAsync(
        [FromForm] string? drawn, HttpContext context, TokamaDbContext db, TimeProvider time, ILogger<DigestsFeature> logger,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        IResult Answer(string outcome, string location)
        {
            logger.RunNow(outcome);
            context.Response.Headers.Location = location;
            return Results.StatusCode(StatusCodes.Status303SeeOther);
        }

        // The second tap of a double tap can land on the button: the page moved under the finger. It does
        // nothing: with a 204 the page stays, and so does a notice that is shown once.
        var waited = PageTime.Waited(time, drawn, PageTime.DoubleTap);
        if (waited == false)
        {
            logger.RunNow("too_soon");
            return Results.NoContent();
        }

        // No readable time: a page that was open during a deploy. It is drawn again, and then the button works.
        if (waited is null)
        {
            return Answer("no_page_time", "/today");
        }

        // Locked: a run cannot start, and no second request can pass, until this one is decided.
        var mine = db.Schedules;
        await mine.ExecuteUpdateAsync(set => set.SetProperty(s => s.LockedUntil, s => s.LockedUntil), ct);
        var schedules = await mine.AsNoTracking().ToListAsync(ct);
        if (schedules.Count == 0)
        {
            return Answer("no_schedule", "/settings/schedule");
        }

        var now = time.GetUtcNow();
        // A row older than the lease was left by a dead worker, and only the next claim marks it.
        var alive = now - Schedule.RunLease;
        if (await db.Digests.AnyAsync(d => d.Status == DigestStatus.Running && d.StartedAt >= alive, ct))
        {
            return Answer("running", "/today");
        }

        var counted = RunLimit.Counted(db, now);
        var byHand = counted.Where(d => d.Trigger == DigestTrigger.Manual);
        // The latest of the waits; Max passes over a null.
        DateTimeOffset?[] free =
        [
            await counted.MaxAsync(d => (DateTimeOffset?)d.StartedAt, ct) + _cooldown,
            await RunLimit.FreeAtAsync(counted, Digest.RunsPerDay, ct),
            await RunLimit.FreeAtAsync(byHand, RunLimit.RunNowPerDay(schedules[0].Times.Length), ct),
        ];
        if (free.Max() - now is { } left && left > TimeSpan.Zero)
        {
            var seconds = (long)Math.Ceiling(left.TotalSeconds);
            return Answer("wait", "/today?wait=" + seconds.ToString(CultureInfo.InvariantCulture));
        }

        // An overdue row keeps its place in the queue.
        await db.Schedules.ExecuteUpdateAsync(
            set => set
                .SetProperty(s => s.NextDueAt, s => s.NextDueAt <= now ? s.NextDueAt : now)
                .SetProperty(s => s.RunNowAt, now),
            ct);
        await transaction.CommitAsync(ct);
        return Answer("queued", "/today");
    }
}
