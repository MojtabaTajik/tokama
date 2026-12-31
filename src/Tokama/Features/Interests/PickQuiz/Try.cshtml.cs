using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>The wait for a try. It reloads by itself and writes nothing.</summary>
public sealed class TryModel(TokamaDbContext db) : PageModel
{
    /// <summary>How soon the page looks again. A run takes about a minute.</summary>
    private const string _refreshSeconds = "5";

    /// <summary>How many articles the quiz holds.</summary>
    public int Articles { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await TryStore.UnderWayAsync(db, ct))
        {
            return LocalRedirect("/interests");
        }

        Articles = await db.QuizArticles.CountAsync(ct);
        Response.Headers["Refresh"] = _refreshSeconds;
        return Page();
    }
}
