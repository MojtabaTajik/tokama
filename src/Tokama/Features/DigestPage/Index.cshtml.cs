using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Shared.Auth;
using Tokama.Shared.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Web;
using Tokama.Shared.Web.Slots;

namespace Tokama.Features.DigestPage;

public sealed class IndexModel(
    TokamaDbContext db, ICurrentUser currentUser, TimeProvider clock, PageSlotRegistry slots, IEnumerable<INextBook> books) : PageModel
{
    /// <summary>How often a running digest reloads the page. A run takes a minute or two.</summary>
    private const string _refreshSeconds = "15";

    public TodayView View { get; private set; } = null!;

    public async Task OnGetAsync(string? wait, CancellationToken ct)
    {
        var view = await TodayQuery.LoadAsync(db, clock.GetUtcNow(), ct);
        // Not registered while the weekly book is switched off.
        var book = books.SingleOrDefault();
        long[] shown = [.. view.Picks.Select(p => p.PickId), .. view.Earlier.Select(r => r.PickId)];
        View = view with
        {
            WaitText = RunNowWait.Text(wait),
            NextBook = book is null ? new HashSet<long>() : await book.PicksThatCanJoinAsync(currentUser.UserId, shown, ct),
            Feedback = slots.ComponentsFor(PageSlots.TodayFeedback).Count > 0,
        };

        if (View.State is TodayState.NoDigest or TodayState.Running)
        {
            ViewData[ShellFlags.Moment] = true;
        }

        if (View.State == TodayState.Running)
        {
            Response.Headers["Refresh"] = _refreshSeconds;
        }
    }
}
