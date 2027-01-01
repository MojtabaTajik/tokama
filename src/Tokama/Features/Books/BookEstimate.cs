using Tokama.Features.Books.Writing;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Books;

/// <summary>
/// What a book from the reader's pieces would cost on their model, from the limits of the writer. Arithmetic, not a
/// measurement: the low end has one chapter for every three pieces and no thinking, the high end one chapter for each
/// piece and 2,000 tokens of thinking in each call. Each chapter is checked by a second call, which reads its pieces and
/// its text again.
/// </summary>
internal static class BookEstimate
{
    private const int _ordinaryPiece = 6_000;
    private const int _charactersPerToken = 4;
    private const int _promptTokens = 3_000;
    private const int _outlineTokensPerPiece = 250;
    private const decimal _tokensPerWord = 1.5m;
    private const int _thinkingTokens = 2_000;
    private const int _checkPromptPerChapter = 1_000;
    private const int _flagTokensPerChapter = 300;
    private const int _maxChapters = 6;

    /// <summary>With fewer pieces than <paramref name="minimum"/>, ordinary articles fill the rest.</summary>
    /// <param name="interestsChars">The length of the reader's list, which the outline and every chapter carry.</param>
    public static (decimal Low, decimal High) Of(IReadOnlyCollection<BookPiece> pieces, int minimum, int interestsChars, AiModel model)
    {
        var written = pieces.Where(p => !p.IsPointer).Take(BookDay.MaxPieces).Select(p => Math.Min(p.Characters, p.Medium == SaveKind.Episode ? BookPrompt.EpisodeJsonChars : BookPrompt.PieceJsonChars))
            .ToList();
        while (written.Count < minimum)
        {
            written.Add(_ordinaryPiece);
        }

        var characters = written.Sum();
        var words = (int)(Math.Min(written.Count * BookPrompt.WordsPerPiece, BookPrompt.WordsPerBook) * _tokensPerWord);

        AiUsage Usage(int chapters, bool thinking) => new(
            ((1 + chapters) * (_promptTokens + (interestsChars / _charactersPerToken))) + (chapters * _checkPromptPerChapter) + (written.Count * _outlineTokensPerPiece)
                + (2 * (characters / _charactersPerToken)) + words,
            words + (chapters * _flagTokensPerChapter) + (thinking ? (1 + (2 * chapters)) * _thinkingTokens : 0),
            0,
            0);

        return (
            AiCost.Calculate(model, Usage(Math.Clamp((written.Count + 2) / 3, 1, _maxChapters), thinking: false)),
            AiCost.Calculate(model, Usage(Math.Clamp(written.Count, 1, _maxChapters), thinking: true)));
    }
}
