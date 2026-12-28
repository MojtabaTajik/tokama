using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Tokama.Features.Feeds;

/// <summary>What the notice above the add box says.</summary>
public enum FeedNotice
{
    None,
    Added,
    Already,
    Removed,
    TooLateToUndo,
}

public sealed class IndexModel(
    FeedStore store, AddFeedFlow flow, UndoTokens undo, TimeProvider time,
    IOptions<FeedsOptions> options)
    : PageModel
{
    public const string RefusedText = "Tokama can’t read that address.";

    /// <summary>The one value of <c>sort</c> that changes the order, and the only one written back into an address.</summary>
    private const string _busy = "busy";

    public FeedNotice Notice { get; private set; }

    /// <summary>The displayed title the notice names.</summary>
    public string? NoticeTitle { get; private set; }

    /// <summary>The Undo token of a "Removed" notice, posted back by its button.</summary>
    public string? UndoToken { get; private set; }

    /// <summary>What was typed, kept in the box after an error. Set by the handler, not read from the form.</summary>
    public string? Address { get; private set; }

    public string? UrlError { get; private set; }

    /// <summary>The add failed because the address sends too much. The form words it, because the sentence has a link.</summary>
    public bool AddressTooLarge { get; private set; }

    public IReadOnlyList<FeedRow> Rows { get; private set; } = [];

    /// <summary>The <c>next</c> of the address: the row below the removed or restored feed. Only compared with shown rows.</summary>
    private long? _next;

    /// <summary>The added notice answers an Undo: the feed was there before.</summary>
    public bool Undone { get; private set; }

    /// <summary>After Remove and after Undo the notice stands in the list, where the row is, not at the top.</summary>
    public bool NoticeInList => Rows.Count > 0 && (Notice == FeedNotice.Removed || (Notice == FeedNotice.Added && Undone));

    /// <summary>The shown row the notice stands above; null puts it after the last one.</summary>
    public long? NoticeBefore => Rows.Any(r => r.Id == _next) ? _next : null;

    /// <summary>The followed feeds as the cap counts them.</summary>
    public int Count { get; private set; }

    public string CountText => FeedRowText.CountText(Count, options.Value.Max);

    public DateTimeOffset Now => time.GetUtcNow();

    public bool BusiestFirst { get; private set; }

    /// <summary>The sort line shows once some row has a rate to sort by.</summary>
    public bool CanSort => Rows.Any(r => FeedRowText.PostsPerDay(r, Now) is not null);

    /// <summary>Several feeds were found: the card that asks which one.</summary>
    public AddOutcome? Several { get; private set; }

    /// <summary>The first-run layout: no feeds yet, and not asking which of several to follow.</summary>
    public bool FirstRun => Count == 0 && Several is null;

    public async Task<IActionResult> OnGetAsync(long? added, long? already, string? removed, long? next, string? sort, CancellationToken ct)
    {
        BusiestFirst = sort == _busy;
        _next = next;
        Undone = added is not null && next == added;
        if (added is { } addedId && await store.FollowedTitleAsync(addedId, ct) is { } addedTitle)
        {
            Notice = FeedNotice.Added;
            NoticeTitle = addedTitle;
        }
        else if (already is { } alreadyId && await store.FollowedTitleAsync(alreadyId, ct) is { } alreadyTitle)
        {
            Notice = FeedNotice.Already;
            NoticeTitle = alreadyTitle;
        }
        else if (undo.TryRead(removed, out var feedId) == UndoState.Ok &&
                 await store.FeedTitleAsync(feedId, ct) is { } removedTitle)
        {
            Notice = FeedNotice.Removed;
            NoticeTitle = removedTitle;
            UndoToken = removed;
        }

        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? url, CancellationToken ct)
    {
        Address = url;
        return await ShowAsync(await flow.AddAsync(url, ct), ct);
    }

    public async Task<IActionResult> OnPostChooseAsync(string? feedUrl, CancellationToken ct)
    {
        Address = feedUrl;
        return await ShowAsync(await flow.ChooseAsync(feedUrl, ct), ct);
    }

    public async Task<IActionResult> OnPostRemoveAsync(long feedId, long? next, string? sort, CancellationToken ct)
    {
        if (!await store.RemoveAsync(feedId, ct))
        {
            return NotFound();
        }

        BusiestFirst = sort == _busy;
        var url = "/feeds?removed=" + Uri.EscapeDataString(undo.Create(feedId));
        return LocalRedirect(KeepOrder(next is null ? url : url + "&next=" + next));
    }

    public async Task<IActionResult> OnPostUndoAsync(string? token, string? sort, CancellationToken ct)
    {
        BusiestFirst = sort == _busy;
        var state = undo.TryRead(token, out var feedId);
        if (state == UndoState.Invalid || await store.FeedTitleAsync(feedId, ct) is not { } title)
        {
            return NotFound();
        }

        if (state == UndoState.Expired)
        {
            Notice = FeedNotice.TooLateToUndo;
            NoticeTitle = title;
            await LoadAsync(ct);
            return Page();
        }

        // The cap is checked again: remove, add another, then Undo cannot pass it.
        return await store.SubscribeAsync(feedId, ct) switch
        {
            SubscribeResult.AtCap => await ShowAsync(new AddOutcome { Kind = AddKind.AtCap }, ct),
            _ => LocalRedirect(KeepOrder($"/feeds?added={feedId}&next={feedId}")),
        };
    }

    private string KeepOrder(string url) => BusiestFirst ? url + "&sort=" + _busy : url;

    private async Task<IActionResult> ShowAsync(AddOutcome outcome, CancellationToken ct)
    {
        switch (outcome.Kind)
        {
            case AddKind.Added:
                return LocalRedirect("/feeds?added=" + outcome.FeedId);
            case AddKind.AlreadyFollowing:
                return LocalRedirect("/feeds?already=" + outcome.FeedId);
            case AddKind.Several:
                Several = outcome;
                break;
            case AddKind.TooLarge:
                AddressTooLarge = true;
                break;
            default:
                UrlError = ErrorText(outcome.Kind, options.Value.Max);
                break;
        }

        await LoadAsync(ct);
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Count = await store.CountAsync(ct);
        if (Count > 0 && Several is null)
        {
            Rows = await store.ListAsync(BusiestFirst, ct);
        }
    }

    private static string ErrorText(AddKind kind, int max) => kind switch
    {
        AddKind.Empty => "Enter the address of a site or feed.",
        AddKind.Refused => RefusedText,
        AddKind.Unreachable => "Tokama couldn’t reach this site. Check the address, or try again later.",
        AddKind.AtCap => $"You follow {max} feeds, the most allowed. Remove one to add another.",
        _ => "Tokama couldn’t find a feed at this address. Try the site’s home page, or paste the feed address if you know it.",
    };
}
