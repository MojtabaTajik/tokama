using System.Globalization;
using System.Text;

namespace Tokama.Features.Books.Epub;

/// <summary>What of a title can be drawn, and how it breaks into lines. The font is given as two questions.</summary>
internal static class CoverText
{
    /// <summary>
    /// The title without what the font has no glyph for. Empty when it can't be drawn: a letter or a digit is missing
    /// (a title with holes says something else than the title), an accent has no character of its own with its letter,
    /// or no letter or digit is left. A missing symbol or emoji is only dropped.
    /// </summary>
    public static string Drawable(string title, Func<int, bool> hasGlyph)
    {
        var kept = new StringBuilder();
        // Nothing here shapes text, so an accent has to be one character with its letter.
        foreach (var rune in title.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            // A no-break space stays itself, so no line ends at it.
            if (Rune.IsWhiteSpace(rune) && rune.Value is not (0xA0 or 0x202F))
            {
                kept.Append(' ');
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            // The keycap is a mark by its category and part of an emoji by its use.
            if (category is UnicodeCategory.Control or UnicodeCategory.Format || IsVariationSelector(rune) || rune.Value == 0x20E3)
            {
                continue;
            }

            // Nothing would set a mark on its letter.
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                return "";
            }

            if (hasGlyph(rune.Value))
            {
                kept.Append(rune.ToString());
            }
            else if (Rune.IsLetterOrDigit(rune))
            {
                return "";
            }
        }

        var drawable = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return drawable.EnumerateRunes().Any(Rune.IsLetterOrDigit) ? drawable : "";
    }

    /// <summary>
    /// The first size step whose lines are few enough (the last one takes as many as it needs), with its lines evened
    /// out: the width narrows while the number of lines stays.
    /// </summary>
    /// <param name="text">Words with one space between them.</param>
    /// <param name="maxLines">How many lines each step allows, largest size first.</param>
    /// <param name="measure">The width of a text at a step.</param>
    public static (int Step, IReadOnlyList<string> Lines) Fit(
        string text, IReadOnlyList<int> maxLines, float width, float minWidth, float narrowBy, Func<int, string, float> measure)
    {
        var step = 0;
        var lines = Wrap(text, width, t => measure(0, t));
        while (lines.Count > maxLines[step] && step < maxLines.Count - 1)
        {
            step++;
            lines = Wrap(text, width, t => measure(step, t));
        }

        // Never narrower than a whole word: evening out must not cut one.
        var floor = text.Split(' ').Select(w => measure(step, w)).Where(w => w <= width).Append(minWidth).Max();
        for (var narrower = width - narrowBy; narrower >= floor; narrower -= narrowBy)
        {
            var evened = Wrap(text, narrower, t => measure(step, t));
            if (evened.Count != lines.Count)
            {
                break;
            }

            lines = evened;
        }

        return (step, lines);
    }

    /// <summary>First fit, at spaces. A word wider than a line starts its own and breaks between any two characters.</summary>
    private static List<string> Wrap(string text, float width, Func<string, float> measure)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split(' '))
        {
            var longer = line.Length == 0 ? word : $"{line} {word}";
            if (measure(longer) <= width)
            {
                line = longer;
                continue;
            }

            if (line.Length > 0)
            {
                lines.Add(line);
            }

            line = "";
            var characters = StringInfo.GetTextElementEnumerator(word);
            while (characters.MoveNext())
            {
                var character = characters.GetTextElement();
                if (line.Length > 0 && measure(line + character) > width)
                {
                    lines.Add(line);
                    line = "";
                }

                line += character;
            }
        }

        lines.Add(line);
        return lines;
    }

    /// <summary>They choose how the character before them looks, as with an emoji; no font needs a glyph for them.</summary>
    private static bool IsVariationSelector(Rune rune) => rune.Value is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);
}
