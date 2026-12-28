using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Profiles;

namespace Tokama.Features.Onboarding.Components.OnboardingStrip;

/// <summary>Shows on the three step pages until the reader's first successful digest.</summary>
public sealed class OnboardingStripViewComponent(TokamaDbContext db) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        // The path is checked before any query, so no other page pays for the strip.
        var path = Request.Path.Value ?? "/";
        if (!SetupStrip.IsOn(path))
        {
            return Content(string.Empty);
        }

        var ct = HttpContext.RequestAborted;
        if (await db.Digests.AnyAsync(d => d.Status == DigestStatus.Ok, ct))
        {
            return Content(string.Empty);
        }

        var state = await SetupState.ReadAsync(db, ct);
        return View("/Features/Onboarding/Components/OnboardingStrip/Default.cshtml", SetupStrip.For(path, state));
    }
}
