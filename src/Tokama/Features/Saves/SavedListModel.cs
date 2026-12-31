using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Tokama.Features.Saves;

/// <summary>What the two lists share: the page of rows, and the way back to it after a button.</summary>
public abstract class SavedListModel(SavedLibrary library) : PageModel
{
    public abstract bool Archived { get; }

    public SavedPage List { get; private set; } = new([], 1, 1, false, null);

    private string Path => Archived ? "/saved/archive" : "/saved";

    protected SavedLibrary Library => library;

    /// <summary>The save whose card asks before it is archived, and what the card says.</summary>
    public (long SaveId, string Text)? Question { get; private set; }

    public string PageHref(int number) => number > 1 ? $"{Path}?page={number}" : Path;

    // "page" is a route value of Razor Pages itself, so the query's "page" needs its source and another name.
    public async Task OnGetAsync([FromQuery(Name = "page")] int number, [FromQuery] long? ask, CancellationToken ct)
    {
        var asked = Archived ? null : ask;
        List = await library.ListAsync(Archived, number, ct, asked);
        if (asked is { } id && List.Rows.Any(r => r.Id == id) && await library.ArchiveQuestionAsync(id, ct) is { } text)
        {
            Question = (id, text);
        }
    }

    /// <summary>After a button: the same list and page, or 404 for a save that is gone.</summary>
    protected IActionResult Back(bool found, int from) => found ? LocalRedirect(PageHref(from)) : NotFound();
}
