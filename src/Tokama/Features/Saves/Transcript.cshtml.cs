using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Tokama.Features.Saves;

/// <summary>The transcript of one saved episode, for as long as its text is kept.</summary>
public sealed class TranscriptModel(SavedLibrary library) : PageModel
{
    public SavedTranscript Transcript { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(long id, CancellationToken ct)
    {
        if (await library.TranscriptAsync(id, ct) is not { } transcript)
        {
            return NotFound();
        }

        Transcript = transcript;
        return Page();
    }
}
