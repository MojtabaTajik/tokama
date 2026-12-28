using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tokama.Shared.Auth;
using Tokama.Shared.Data;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Text;
using Tokama.Shared.Versioning;

namespace Tokama.Features.Saves;

/// <summary>
/// <c>/settings/extension</c>: connect a browser and remove one. The connection text (this Tokama's address, <c>#</c> and
/// the code) is in the answer to the POST that made the code and nowhere else: no redirect, TempData, cookie or URL carries it, and nothing a request sends is bound to it.
/// </summary>
public sealed class ExtensionModel(ExtensionTokens tokens, TokamaDbContext db, IOptions<SavesOptions> options, TimeProvider time)
    : PageModel
{
    private const string _route = "/settings/extension";

    /// <summary>
    /// The address as the server sees the request. Behind a proxy it can be wrong: the page's script then writes the
    /// browser's own over it.
    /// </summary>
    public string? ConnectionText { get; private set; }

    /// <summary>The reader's zone, for the time until which an unused text works.</summary>
    private string? _zone;

    public bool Removed { get; private set; }

    /// <summary>"Connect a browser" made no code: the last place was taken after the page was drawn.</summary>
    public bool Refused { get; private set; }

    /// <summary>The live browsers, newest first.</summary>
    public IReadOnlyList<ExtensionTokenRow> Browsers { get; private set; } = [];

    /// <summary>The zip of the version that runs here: a newer one could be too new for this Tokama.</summary>
    public static string ZipUrl => AppVersion.Running.IsRelease
        ? SourceRepo.ExtensionZipUrl(AppVersion.Running)
        : SourceRepo.Url + "/releases";

    /// <summary>A browser that has connected. A text that nobody used yet is none.</summary>
    public bool Connected => Browsers.Any(browser => !browser.Unused);

    public string WorksUntil(ExtensionTokenRow browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var known = ScheduleMath.IsValidTimeZone(_zone);
        var until = ScheduleMath.ToLocal(known ? _zone! : "UTC", browser.CreatedAt + ExtensionTokens.UnusedLifetime);
        return until.ToString("HH:mm", CultureInfo.InvariantCulture) + (known ? "" : " UTC");
    }

    public int MaxBrowsers => options.Value.MaxTokens;

    public string ConnectedText(ExtensionTokenRow browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var now = time.GetUtcNow();
        var at = browser.ConnectedAt ?? browser.CreatedAt; // a code nobody used: when it was made
        return at.UtcDateTime.Date == now.UtcDateTime.Date ? "today" : AgeText.Date(at, now);
    }

    public string LastSaveText(ExtensionTokenRow browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        if (browser.LastUsedAt is not { } used)
        {
            return "No saves yet";
        }

        var now = time.GetUtcNow();
        return "Last save " + (AgeText.Recent(now - used) ?? AgeText.Date(used, now));
    }

    public async Task OnGetAsync(string? removed, CancellationToken ct)
    {
        Removed = removed == "1";
        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostConnectAsync(CancellationToken ct)
    {
        var (code, sessionEnded) = await tokens.CreateAsync(SessionStamp.Of(User), ct);
        if (sessionEnded)
        {
            return Challenge();
        }

        // Null at the limit: the page then says why.
        ConnectionText = code is null ? null : $"{Request.Scheme}://{Request.Host}/#{code}";
        Refused = code is null;
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(long browserId, CancellationToken ct) =>
        await tokens.RevokeAsync(browserId, ct) ? LocalRedirect(_route + "?removed=1") : NotFound();

    private async Task LoadAsync(CancellationToken ct)
    {
        Browsers = await tokens.ListAsync(ct);
        if (Browsers.Any(browser => browser.Unused))
        {
            _zone = await db.Schedules.AsNoTracking().Select(s => s.TimeZone).SingleOrDefaultAsync(ct);
        }
    }
}
