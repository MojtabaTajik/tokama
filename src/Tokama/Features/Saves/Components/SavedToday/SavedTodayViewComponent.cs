using Microsoft.AspNetCore.Mvc;

namespace Tokama.Features.Saves.Components.SavedToday;

/// <summary>"Saved by you" on <c>/today</c>: what the reader saved for the digest on the page, or nothing.</summary>
public sealed class SavedTodayViewComponent(SavedLibrary library) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        var (rows, underDigest) = await library.TodayAsync(HttpContext.RequestAborted);
        return rows.Count == 0
            ? Content("")
            : View("/Features/Saves/Components/SavedToday/Default.cshtml", new SavedTodayModel(rows, underDigest));
    }
}

public sealed record SavedTodayModel(IReadOnlyList<SavedRow> Rows, bool UnderDigest);
