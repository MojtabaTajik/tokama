using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tokama.Shared.Ai.Answers;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Books.Writing;

/// <summary>A piece with its text, as the prompts and the checks see it. <paramref name="Number"/> is its number in the prompts.</summary>
/// <param name="Starts">Video and episode: where each segment starts, in code points, and its second.</param>
internal sealed record WriterPiece(
    int Number, BookPiece Piece, string Text, string? Summary, IReadOnlyList<(int Offset, int Seconds)> Starts);

internal sealed record OutlineChapter(string Title, IReadOnlyList<WriterPiece> Pieces);

/// <summary>The outline after the checks.</summary>
internal sealed record BookOutline(string Title, string? Opening, IReadOnlyList<OutlineChapter> Chapters)
{
    private const int _maxChapters = 6;

    /// <returns>
    /// null for an answer that can't be used: no object, a chapter without a title or a piece, an unknown or repeated number,
    /// more than six chapters, or a chapter with nothing but pointers.
    /// </returns>
    public static BookOutline? Read(string answer, IReadOnlyList<WriterPiece> pieces)
    {
        using var document = BookAnswer.Parse(answer, "chapters");
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        var free = pieces.ToDictionary(p => p.Number);
        var chapters = new List<OutlineChapter>();
        foreach (var element in JsonText.GetProperty(root, "chapters")!.Value.EnumerateArray())
        {
            var mine = new List<WriterPiece>();
            foreach (var number in BookAnswer.Numbers(element, "pieces") ?? [])
            {
                if (!free.Remove(number, out var piece))
                {
                    return null;
                }

                mine.Add(piece);
            }

            var title = BookAnswer.Clean(element, "title", 120);
            if (title.Length == 0 || mine.All(p => p.Piece.IsPointer))
            {
                return null;
            }

            // The book says that every number was found in its source, so a title with another number is not used.
            chapters.Add(new OutlineChapter(BookNumbers.AllIn(title, mine) ? title : BookAnswer.Cut(mine[0].Piece.Title, 120), mine));
        }

        if (chapters.Count is 0 or > _maxChapters)
        {
            return null;
        }

        var all = chapters.SelectMany(c => c.Pieces).ToList();
        var name = BookAnswer.Clean(root, "title", 120);
        var opening = BookAnswer.Clean(root, "opening", 600);
        return new BookOutline(
            name.Length > 0 && BookNumbers.AllIn(name, all) ? name : chapters[0].Title,
            opening.Length > 0 && BookNumbers.AllIn(opening, all) ? opening : null,
            chapters);
    }
}

/// <param name="Asked">How many blocks the writer gave: the share that must stay is counted from these, also after the check.</param>
internal sealed record BookDraft(BookChapter Chapter, int Asked);

/// <summary>One chapter's answer after the checks. Its numbers are still those of the prompt.</summary>
internal static class BookAnswer
{
    public const int MaxText = 2_000;
    private const int _maxQuote = 300;
    private const int _maxWhy = 200;
    private const int _maxFull = 5;

    /// <summary>A chapter of 3,000 words has about 40. Each quote repeats its source in the e-book, so their number is what makes a file large.</summary>
    private const int _maxBlocks = 60;

    /// <returns>null when there is no object, or when the chapter does not stand (<see cref="Stands"/>).</returns>
    public static BookDraft? ReadChapter(string answer, OutlineChapter chapter)
    {
        using var document = Parse(answer, "blocks");
        if (document is null)
        {
            return null;
        }

        var asked = 0;
        var blocks = new List<BookBlock>();
        foreach (var element in JsonText.GetProperty(document.RootElement, "blocks")!.Value.EnumerateArray().Take(_maxBlocks))
        {
            asked++;
            if ((JsonText.TryGetString(element, "quote", out _) ? Quote(element, chapter) : Paragraph(element, chapter)) is { } block)
            {
                blocks.Add(block);
            }
        }

        return Stands(blocks, asked)
            ? new BookDraft(new BookChapter(chapter.Title, Words(blocks), blocks, Further(document.RootElement, chapter)), asked)
            : null;
    }

    /// <summary>Not when more than half of the blocks were dropped, or when no paragraph is left.</summary>
    public static bool Stands(IReadOnlyList<BookBlock> blocks, int asked) => blocks.Count * 2 >= asked && blocks.Any(b => b.Text is not null);

    /// <summary>Of the texts and quotes together.</summary>
    public static int Words(IReadOnlyList<BookBlock> blocks) =>
        blocks.Sum(b => (b.Text ?? b.Quote!).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);

    private static BookBlock? Paragraph(JsonElement element, OutlineChapter chapter)
    {
        var text = Clean(element, "text", MaxText);
        var sources = (Numbers(element, "sources") ?? []).Distinct()
            .Select(n => chapter.Pieces.FirstOrDefault(p => p.Number == n && !p.Piece.IsPointer))
            .OfType<WriterPiece>().ToList();
        return text.Length > 0 && sources.Count > 0 && BookNumbers.AllIn(text, sources)
            ? new BookBlock(Text: text, Sources: [.. sources.Select(p => p.Number)])
            : null;
    }

    private static BookBlock? Quote(JsonElement element, OutlineChapter chapter)
    {
        JsonText.TryGetString(element, "quote", out var quote);
        var source = chapter.Pieces.FirstOrDefault(p => p.Number == Number(element, "source") && !p.Piece.IsPointer);

        // Too long is dropped, not cut: a cut quote would end in "…", which its source does not have.
        return source is not null
            && PlainText.Length(quote) <= _maxQuote
            && TextNorm.IsEvidenceText(TextNorm.EdgeTrim(quote))
            && QuoteMatcher.QuoteFound("", source.Text, quote)
                ? new BookBlock(Quote: Cut(quote, _maxQuote), Source: source.Number, Seconds: QuoteTime.Find(source.Text, source.Starts, quote),
                    Transcript: source.Piece.Medium == SaveKind.Episode ? true : null)
                : null;
    }

    private static List<BookFurther> Further(JsonElement root, OutlineChapter chapter)
    {
        var full = new List<BookFurther>();
        if (JsonText.GetProperty(root, "full") is not { ValueKind: JsonValueKind.Array } list)
        {
            return full;
        }

        foreach (var element in list.EnumerateArray())
        {
            var why = Clean(element, "why", _maxWhy);
            if (full.Count < _maxFull && why.Length > 0
                && chapter.Pieces.FirstOrDefault(p => p.Number == Number(element, "source")) is { } piece
                && full.All(f => f.Source != piece.Number) && BookNumbers.AllIn(why, [piece]))
            {
                full.Add(new BookFurther(piece.Number, why));
            }
        }

        return full;
    }

    public static JsonDocument? Parse(string answer, string list)
    {
        try
        {
            return AnswerParser.Extract(answer, list);
        }
        catch (BadModelAnswerException)
        {
            return null;
        }
    }

    public static string Clean(JsonElement element, string name, int limit) =>
        JsonText.TryGetString(element, name, out var value) ? Cut(value, limit) : "";

    public static string Cut(string text, int limit) => HtmlText.CleanText(text, limit);

    /// <summary>null when it is not a list of whole numbers.</summary>
    public static List<int>? Numbers(JsonElement element, string name)
    {
        if (JsonText.GetProperty(element, name) is not { ValueKind: JsonValueKind.Array } list)
        {
            return null;
        }

        var numbers = new List<int>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var number))
            {
                return null;
            }

            numbers.Add(number);
        }

        return numbers;
    }

    public static int? Number(JsonElement element, string name) =>
        JsonText.GetProperty(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}

/// <summary>Every number written in digits must be in the title or the text of one of the pieces, in any digits and with any separators.</summary>
internal static partial class BookNumbers
{
    public static bool AllIn(string text, IReadOnlyCollection<WriterPiece> pieces)
    {
        var numbers = Number().Matches(Plain(text)).Select(m => m.Value).ToList();
        if (numbers.Count == 0)
        {
            return true;
        }

        var known = pieces.SelectMany(p => In(p.Piece.Title).Concat(In(p.Text))).ToHashSet(StringComparer.Ordinal);
        return numbers.All(n => known.Contains(One(n)) || n.Split(' ').All(part => known.Contains(One(part))));
    }

    /// <summary>One spelling of each number. "1 200" can also be two numbers beside each other, so it gives all three.</summary>
    internal static HashSet<string> In(string text) =>
        [.. Number().Matches(Plain(text)).SelectMany(m => m.Value.Split(' ').Append(m.Value)).Select(One)];

    /// <summary>1,200 and 1.200 and 1 200 become 1200; 12,5 becomes 12.5; 1.200,50 becomes 1200.50.</summary>
    private static string One(string number)
    {
        var digits = number.Replace(" ", "", StringComparison.Ordinal);
        var last = digits.LastIndexOfAny([',', '.']);
        if (last < 0 || Grouped().IsMatch(digits))
        {
            return digits.Replace(",", "", StringComparison.Ordinal).Replace(".", "", StringComparison.Ordinal);
        }

        // Another mark before the last one groups the thousands.
        var thousands = digits[last] == ',' ? "." : ",";
        return digits.Replace(thousands, "", StringComparison.Ordinal).Replace(',', '.');
    }

    /// <summary>Digits of any script become 0 to 9, and the separators of other scripts and countries the ones used here.</summary>
    private static string Plain(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var i = 0; i < span.Length; i++)
        {
            var c = source[i];
            var between = i > 0 && i + 1 < source.Length && char.IsDigit(source[i - 1]) && char.IsDigit(source[i + 1]);
            span[i] = c switch
            {
                _ when char.IsDigit(c) => (char)('0' + CharUnicodeInfo.GetDecimalDigitValue(c)),
                '\u00A0' or '\u2009' or '\u202F' => ' ',
                '\u066C' or '\'' or '’' when between => ',',
                '\u066B' when between => '.',
                _ => c,
            };
        }
    });

    [GeneratedRegex(@"(?<![\d.,])\d{1,3}(?: \d{3})+(?!\d)(?:[.,]\d+)?|\d+(?:[.,]\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"^\d{1,3}(?:,\d{3})+$|^\d{1,3}(?:\.\d{3})+$", RegexOptions.CultureInvariant)]
    private static partial Regex Grouped();
}
