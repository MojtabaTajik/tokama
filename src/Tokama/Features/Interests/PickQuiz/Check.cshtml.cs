using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Shared.Data;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>"Check my picks": the quiz and its result. Only the two posts change anything.</summary>
public sealed class CheckModel(TokamaDbContext db, TimeProvider clock) : PageModel
{
    private const string _page = "/interests/check";

    internal QuizState State { get; private set; } = null!;

    internal QuizWords Words { get; private set; } = null!;

    /// <summary>By position; filled when the quiz itself is drawn.</summary>
    internal Dictionary<int, ArticleText> Texts { get; private set; } = [];

    /// <summary>The result was asked for.</summary>
    public bool Asked { get; private set; }

    public async Task OnGetAsync(bool result, CancellationToken ct)
    {
        Asked = result;
        State = await QuizStore.StateAsync(db, clock.GetUtcNow(), ct);
        Words = await QuizWords.LoadAsync(db, clock.GetUtcNow(), ct);
        if (State.Quiz is not null && !(result && State.Finished))
        {
            Texts = await QuizStore.TextsAsync(db, State.Articles, ct);
        }
    }

    public async Task<IActionResult> OnPostStartAsync(long from, CancellationToken ct)
    {
        await QuizStore.StartAsync(db, from, clock.GetUtcNow(), ct);
        return LocalRedirect(_page);
    }

    public async Task<IActionResult> OnPostAnswerAsync(long quiz, int position, string? answer, CancellationToken ct)
    {
        if (answer is not ("yes" or "no") || position is < 1 or > QuizChoice.Size)
        {
            return BadRequest();
        }

        await QuizStore.AnswerAsync(db, quiz, position, answer == "yes", ct);
        // Without the script the reader lands on the article they just answered, not on the top of the page.
        return LocalRedirect(FormattableString.Invariant($"{_page}#a{position}"));
    }
}
