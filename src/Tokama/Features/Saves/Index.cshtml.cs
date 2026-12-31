using Microsoft.AspNetCore.Mvc;

namespace Tokama.Features.Saves;

public sealed class IndexModel(SavedLibrary library)
    : SavedListModel(library)
{
    public override bool Archived => false;

    /// <summary>Asks first when the next book would lose the page; the question's own button is the answer.</summary>
    public async Task<IActionResult> OnPostArchiveAsync(long saveId, int from, bool confirmed, CancellationToken ct) =>
        !confirmed && await Library.ArchiveQuestionAsync(saveId, ct) is not null
            ? LocalRedirect(FormattableString.Invariant($"/saved?ask={saveId}"))
            : Back(await Library.ArchiveAsync(saveId, archived: true, ct), from);

    public async Task<IActionResult> OnPostWriteAsync(long saveId, int from, CancellationToken ct) =>
        Back(await Library.WriteAgainAsync(saveId, ct), from);
}
