using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Auth;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;

namespace Tokama.Features.Auth;

/// <summary>
/// The first visit, and the visit after a password reset: it sets the password and, on a new installation, the first
/// schedule. It is open only while <c>account.password_hash</c> is null, and it reads that every time: a reset runs in
/// another process.
/// </summary>
[AllowAnonymous]
[RequestSizeLimit(Password.MaximumBodyBytes)]
[StartPageForTheSignedIn]
public sealed class SetupModel(
    TokamaDbContext db,
    IPasswordHasher<Shared.Data.Entities.Account> hasher,
    IEnumerable<IFirstSchedule> firstSchedules,
    KnownBrowserCookie knownBrowser,
    TimeProvider clock,
    ILogger<SetupModel> logger) : PageModel
{
    private const string _afterSetup = "/feeds";

    // A property, not a handler parameter: Razor Pages writes a handler's arguments to the log at Trace. From the
    // form only: an address is logged and kept.
    [BindProperty]
    [FromForm(Name = "password")]
    public string? PostedPassword { get; set; }

    /// <summary>There is a user already: only the password is gone.</summary>
    public bool AfterReset { get; private set; }

    /// <summary>A time and a zone are asked for while there is no schedule, and Schedules is on.</summary>
    public bool AsksSchedule { get; private set; }

    /// <summary>The form came back from a post: the password field takes the focus, and the zone stays.</summary>
    public bool Posted { get; private set; }

    public string Time { get; private set; } = "07:00";

    public string ShownZone { get; private set; } = "UTC";

    /// <summary>Built on each call: read it once.</summary>
    internal TimeZoneList Zones => TimeZoneOptions.Build(ShownZone, clock.GetUtcNow());

    public string? PasswordError { get; private set; }

    public string? TimeError { get; private set; }

    public string? ZoneError { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await HasPasswordAsync(ct))
        {
            return NotFound();
        }

        await ShowAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? time, string? timeZone, CancellationToken ct)
    {
        // Before anything else, so that a closed setup never costs a hash.
        if (await HasPasswordAsync(ct))
        {
            return LocalRedirect("/signin");
        }

        await ShowAsync(ct);
        Posted = true;

        if (!Password.IsLongEnough(PostedPassword))
        {
            PasswordError = "That’s too short. Use 12 characters or more.";
        }

        string? zone = null;
        var at = default(TimeOnly);
        if (AsksSchedule)
        {
            Time = time ?? "";
            zone = ScheduleMath.NormalizeTimeZone(timeZone);
            ShownZone = zone ?? "UTC";
            if (zone is null)
            {
                ZoneError = "Pick a time zone from the list.";
            }

            if (!TimeOnly.TryParseExact(time, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out at) || at.Second != 0)
            {
                TimeError = "Enter a time, such as 07:00.";
            }
        }

        if (PasswordError is not null || TimeError is not null || ZoneError is not null)
        {
            return Page();
        }

        var hash = hasher.HashPassword(new Shared.Data.Entities.Account(), PostedPassword!);
        var now = clock.GetUtcNow();
        var stamp = SessionStamp.New();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // The one gate. It is the first write: a second setup waits here and then changes nothing.
        var closed = await db.Accounts
            .Where(a => a.Id == Shared.Data.Entities.Account.OnlyId && a.PasswordHash == null)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.PasswordHash, hash).SetProperty(a => a.SessionStamp, stamp), ct);
        if (closed == 0)
        {
            await transaction.RollbackAsync(ct);
            return LocalRedirect("/signin");
        }

        // The bridge until the user table goes: the one user and their profile, made here.
        var created = false;
        var userId = await db.Users.OrderBy(u => u.Id).Select(u => (long?)u.Id).FirstOrDefaultAsync(ct);
        if (userId is null)
        {
            var user = new User { Status = UserStatus.Active, CreatedAt = now };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            db.Profiles.Add(new Profile { UserId = user.Id, CreatedAt = now });
            await db.SaveChangesAsync(ct);
            userId = user.Id;
            created = true;
        }

        if (AsksSchedule)
        {
            foreach (var first in firstSchedules)
            {
                created |= await first.CreateAsync(zone!, at, ct);
            }
        }
        // End of the bridge.

        await db.Users.ExecuteUpdateAsync(set => set.SetProperty(u => u.LastSignInAt, now), ct);
        await transaction.CommitAsync(ct);

        AuthLog.SetUp(logger, userId.Value);
        await Session.SignInAsync(HttpContext, knownBrowser, userId.Value, stamp);
        return LocalRedirect(created ? _afterSetup : ReturnPath.AfterSignIn);
    }

    private Task<bool> HasPasswordAsync(CancellationToken ct) => db.Accounts.AnyAsync(a => a.PasswordHash != null, ct);

    private async Task ShowAsync(CancellationToken ct)
    {
        AfterReset = await db.Users.AnyAsync(ct);
        AsksSchedule = firstSchedules.Any() && !await db.Schedules.AnyAsync(ct);
    }
}
