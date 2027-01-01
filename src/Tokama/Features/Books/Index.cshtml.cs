using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Features.Books.Kindle;
using Tokama.Shared.Web;

namespace Tokama.Features.Books;

/// <summary>
/// Where the weekly book's forms post: its card on the schedule page, and the offer on <c>/today</c>. It has no page of
/// its own: every answer is a redirect, and the card says the rest. The offer and the off state send only the button's
/// name, so the buttons are read before the form's fields are checked.
/// </summary>
public sealed class IndexModel(BookStore store, KindleStore kindleStore, RefusedKindleAddress refused) : PageModel
{
    // After a mistake: no fragment, so that the refused field takes the focus. A browser ignores autofocus behind one.
    private const string _page = "/settings/schedule";
    private const string _card = _page + "#book";
    private const string _kindlePart = _page + "#kindle";

    [BindProperty]
    public int? Day { get; set; }

    [BindProperty]
    public string? Time { get; set; }

    [BindProperty]
    public int? Minimum { get; set; }

    [BindProperty(Name = "on")]
    public string? TurnOn { get; set; }

    [BindProperty]
    public string? Later { get; set; }

    [BindProperty]
    public string? Off { get; set; }

    [BindProperty(Name = TypedInput.Digest)]
    public string? KeptDigest { get; set; }

    [BindProperty(Name = TypedInput.Book)]
    public string? KeptBook { get; set; }

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        TypedInput.Hold(TempData, TypedInput.Digest, KeptDigest);
        TypedInput.Hold(TempData, TypedInput.Book, KeptBook);
    }

    /// <summary>Leads to the card. <paramref name="kindle"/>, <c>open</c> or <c>change</c>, to its Kindle part.</summary>
    public async Task<IActionResult> OnGetAsync([FromQuery] string? kindle, CancellationToken ct)
    {
        if (kindle == "change")
        {
            TempData[BookFlags.KindleChange] = true;
            return LocalRedirect(_page);
        }

        if (kindle == "open")
        {
            TempData[BookFlags.KindleOpen] = true;
            return await ToKindleAsync(ct);
        }

        return LocalRedirect(_card);
    }

    public async Task<IActionResult> OnPostKindleAsync(string? address, CancellationToken ct)
    {
        if (KindleAddress.Read(address) is { } read)
        {
            if (await kindleStore.SetAddressAsync(read, ct))
            {
                TempData[BookFlags.KindleSaved] = true;
            }

            return await ToKindleAsync(ct);
        }

        refused.Keep(address);
        TempData[BookFlags.KindleRefused] = true;
        return LocalRedirect(_page);
    }

    public async Task<IActionResult> OnPostKindleSendAsync(CancellationToken ct)
    {
        switch (await kindleStore.AskAsync(null, ct))
        {
            case KindleAsk.Waiting:
                TempData[BookFlags.KindleSent] = true;
                break;
            case KindleAsk.Limit:
                TempData[BookFlags.KindleLimit] = true;
                break;
        }

        return await ToKindleAsync(ct);
    }

    /// <summary>Also without a mail account: a page that is still open can take the address away.</summary>
    public async Task<IActionResult> OnPostKindleStopAsync(CancellationToken ct)
    {
        await kindleStore.SetAddressAsync(null, ct);
        // The reader stays in the part they pressed in.
        TempData[BookFlags.KindleOpen] = true;
        return await ToKindleAsync(ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (TurnOn is not null)
        {
            await store.TurnOnAsync(ct);
            return LocalRedirect(_card);
        }

        if (Later is not null)
        {
            await store.DeclineAsync(ct);
            return LocalRedirect("/today");
        }

        if (Off is not null)
        {
            if (await store.TurnOffAsync(ct))
            {
                TempData[BookFlags.Stopped] = true;
            }

            return LocalRedirect(_card);
        }

        // The form cannot send these: its day is a list and its minimum one of four radios.
        if (!ModelState.IsValid || Day is not (>= 1 and <= 7) || Minimum is not (3 or 5 or 10 or 15))
        {
            return BadRequest();
        }

        if (!TimeOnly.TryParseExact(Time, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            || at.Second != 0)
        {
            // A time field shows nothing but a time, so only the two choices go back.
            (TempData[BookFlags.RefusedDay], TempData[BookFlags.RefusedMinimum]) = (Day.Value, Minimum.Value);
            return LocalRedirect(_page);
        }

        if (await store.SaveAsync((short)Day.Value, at, (short)Minimum.Value, ct))
        {
            TempData[BookFlags.Saved] = true;
        }

        return LocalRedirect(_card);
    }

    // A book that is off has no Kindle part to land on.
    private async Task<IActionResult> ToKindleAsync(CancellationToken ct) =>
        LocalRedirect(await store.IsOnAsync(ct) ? _kindlePart : _card);
}
