using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Versioning;

namespace Tokama.Features.Updates;

/// <summary>Which card the page shows; the first that applies, in this order.</summary>
public enum UpdateCard
{
    Off,
    Newer,

    /// <summary>The last try failed, after an earlier answer.</summary>
    Failed,

    /// <summary>The last try failed and none ever got an answer, as while there is no release to find.</summary>
    NeverAnswered,
    UpToDate,
    NotAskedYet,
}

public sealed class AboutModel(TokamaDbContext db, AppVersion running, TimeProvider time) : PageModel
{
    internal const string Route = "/settings/about";

    /// <summary>A browser posts nothing for an unticked box, so a missing field means off.</summary>
    [BindProperty(Name = "check")]
    public bool Check { get; set; }

    public AppVersion Running => running;

    public UpdateState State { get; private set; } = null!;

    public UpdateCard Card { get; private set; }

    /// <summary>The newer version, on <see cref="UpdateCard.Newer"/> only.</summary>
    public AppVersion? Newer { get; private set; }

    /// <summary>The day of its release, in the reader's zone.</summary>
    public string? Released { get; private set; }

    /// <summary>When the last good answer came: "today at 06:12", "on 22 December at 06:12".</summary>
    public string? Answered { get; private set; }

    // The two steps of the way back speak of the same update. The page is read from the version that is running, so the
    // last update that happened comes first: who opens this because it broke something runs what it installed. With
    // none yet, the newer one that is out, read ahead of it. The copy exists only if that update changed the database.

    /// <summary>The version step 3 gives as its example: the one before the last update, or this one.</summary>
    public string Before => State.PreviousVersion ?? running.ToString();

    /// <summary>
    /// How the name of the copy to put back starts, <c>before-&lt;new&gt;-from-&lt;old&gt;</c>; null when no update
    /// happened and none is out.
    /// </summary>
    public string? CopyName =>
        State.PreviousVersion is { } previous ? $"before-{running}-from-{previous}"
        : Newer is not null ? $"before-{Newer}-from-{running}"
        : null;

    public async Task OnGetAsync(CancellationToken ct)
    {
        State = await db.UpdateStates.AsNoTracking().SingleAsync(ct);
        var zone = await db.Schedules.Select(s => s.TimeZone).SingleOrDefaultAsync(ct);

        Newer = NewerVersion.In(State, running);
        Card = !State.CheckEnabled ? UpdateCard.Off
            : Newer is not null ? UpdateCard.Newer
            : State.FailedAt is not null ? (State.AnsweredAt is null ? UpdateCard.NeverAnswered : UpdateCard.Failed)
            : State.AnsweredAt is not null ? UpdateCard.UpToDate
            : UpdateCard.NotAskedYet;

        if (State.AnsweredAt is { } answered)
        {
            Answered = TimeText.When(answered, time.GetUtcNow(), zone);
        }

        if (State.LatestPublishedAt is { } published)
        {
            var local = ScheduleMath.ToLocal(ScheduleMath.IsValidTimeZone(zone) ? zone! : "UTC", published);
            Released = local.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        }
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        // A value that is not a bool must not silently switch the check off.
        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        var check = Check;
        await db.UpdateStates.ExecuteUpdateAsync(row => row.SetProperty(u => u.CheckEnabled, check), ct);
        return LocalRedirect(Route);
    }
}
