using Tokama.Shared.Text;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>An article's text as the quiz shows it.</summary>
/// <param name="Start">What shows at first: about four lines.</param>
/// <param name="Full">All of it, for "Show more"; null when <paramref name="Start"/> hides nothing.</param>
internal sealed record ArticleText(string Start, string? Full)
{
    private const int _startChars = 220;

    /// <summary>A text up to this long shows whole: "Show more" for a few words more is not worth a press.</summary>
    private const int _wholeChars = 280;

    public static ArticleText Of(string text) => PlainText.Length(text) <= _wholeChars
        ? new ArticleText(text, null)
        : new ArticleText(Excerpt.Of(text, _startChars), text);
}
