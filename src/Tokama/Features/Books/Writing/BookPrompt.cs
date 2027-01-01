using System.Text;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Books.Writing;

/// <summary>
/// What the model reads. The system prompts are <c>BookOutlinePrompt.md</c>, <c>BookChapterPrompt.md</c> and
/// <c>BookCheckPrompt.md</c>. A user message holds the pieces' numbers, titles, sites and texts, and the word target or
/// the chapter's paragraphs: no address and no ids. The outline and the chapters also get the reader's interests, when
/// they have saved a list; the check does not need them.
/// </summary>
internal static class BookPrompt
{
    public const int OutlineTokens = 8_000;
    public const int ChapterTokens = 16_000;

    /// <summary>As a chapter: the answer holds whole corrected paragraphs, and a cut answer leaves the chapter unchecked.</summary>
    public const int CheckTokens = 16_000;

    private const int _excerpt = 600;

    /// <summary>As for a save. The title of a feed's item has no limit of its own.</summary>
    private const int _title = 300;
    public const int WordsPerPiece = 600;
    private const int _wordsPerChapter = 3_000;
    public const int WordsPerBook = 6_600;
    public const int PieceJsonChars = 24_000;

    /// <summary>An episode's whole transcript, which is at most 150,000 characters, and its escapes.</summary>
    public const int EpisodeJsonChars = 200_000;

    /// <summary>
    /// The texts of one chapter together, as they are sent (<see cref="PromptText.WireLength"/>): a quarter of what a digest may
    /// send, because a book is written while a digest may be running. Only a chapter from many pieces or long episodes, or in a
    /// script outside ASCII, is cut.
    /// </summary>
    private const int _chapterWireChars = 500_000;

    public static string OutlineSystem { get; } = Load("BookOutlinePrompt.md");

    public static string ChapterSystem { get; } = Load("BookChapterPrompt.md");

    public static string CheckSystem { get; } = Load("BookCheckPrompt.md");

    public static string Outline(IReadOnlyList<WriterPiece> pieces, string? interests) =>
        Interests(interests)
        + $"<pieces>\n{PromptText.Json(pieces.Select(p => new
        {
            number = p.Number,
            title = BookAnswer.Cut(p.Piece.Title, _title),
            site = p.Piece.Site,
            only_for_full = p.Piece.IsPointer,
            about = p.Summary ?? BookAnswer.Cut(p.Text, _excerpt),
        }))}\n</pieces>\n";

    public static string Chapter(BookOutline outline, OutlineChapter chapter, string? interests) =>
        Interests(interests)
        + $"<book>\n{PromptText.Json(outline.Title)}\n</book>\n\n"
        + $"<chapter>\n{PromptText.Json(chapter.Title)}\n</chapter>\n\n"
        + $"<words>\n{Words(outline, chapter)}\n</words>\n\n"
        + Pieces(chapter);

    /// <summary>The chapter's pieces as its writer got them, and its paragraphs: the model's own words are untrusted too.</summary>
    public static string Check(OutlineChapter chapter, BookChapter written) =>
        Pieces(chapter)
        + $"\n<paragraphs>\n{PromptText.Json(written.Blocks.Where(x => x.Text is not null)
            .Select((x, i) => new { n = i + 1, text = x.Text, sources = x.Sources }))}\n</paragraphs>\n";

    private static string Pieces(OutlineChapter chapter)
    {
        var texts = Texts(chapter.Pieces);
        return $"<pieces>\n{PromptText.Json(chapter.Pieces.Select(p => new
        {
            number = p.Number,
            title = BookAnswer.Cut(p.Piece.Title, _title),
            site = p.Piece.Site,
            kind = p.Piece.Medium switch
            {
                SaveKind.Video => "video",
                SaveKind.Episode => "episode",
                _ => "page",
            },
            only_for_full = p.Piece.IsPointer,
            text = texts[p.Number],
        }))}\n</pieces>\n";
    }

    /// <summary>
    /// What each piece's text is sent as, by its number. A page or a video has at most an equal part of the chapter. The
    /// episodes share what the others left, the shortest first, so that none gets less than an equal part.
    /// </summary>
    private static Dictionary<int, string> Texts(IReadOnlyList<WriterPiece> pieces)
    {
        var part = _chapterWireChars / pieces.Count;
        var left = _chapterWireChars;
        var texts = new Dictionary<int, string>();
        foreach (var p in pieces.Where(p => p.Piece.Medium != SaveKind.Episode))
        {
            texts[p.Number] = PromptText.CutToJsonLength(p.Text, PieceJsonChars, part);
            left -= PromptText.WireLength(PromptText.Json(texts[p.Number]));
        }

        var episodes = pieces.Where(p => p.Piece.Medium == SaveKind.Episode)
            .OrderBy(p => PromptText.WireLength(PromptText.Json(p.Text))).ToList();
        foreach (var (done, p) in episodes.Index())
        {
            texts[p.Number] = PromptText.CutToJsonLength(p.Text, EpisodeJsonChars, left / (episodes.Count - done));
            left -= PromptText.WireLength(PromptText.Json(texts[p.Number]));
        }

        return texts;
    }

    private static string Interests(string? interests) =>
        string.IsNullOrWhiteSpace(interests) ? "" : PromptText.InterestsBlock(interests) + "\n\n";

    /// <summary>600 for each piece with a text, at most 3,000 a chapter, and all chapters together at most 6,600.</summary>
    internal static int Words(BookOutline outline, OutlineChapter chapter)
    {
        static int Wish(OutlineChapter c) => Math.Min(c.Pieces.Count(p => !p.Piece.IsPointer) * WordsPerPiece, _wordsPerChapter);
        var all = outline.Chapters.Sum(Wish);
        return all <= WordsPerBook ? Wish(chapter) : Wish(chapter) * WordsPerBook / all;
    }

    private static string Load(string file)
    {
        var name = $"Tokama.Features.Books.Writing.{file}";
        using var stream = typeof(BookPrompt).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
