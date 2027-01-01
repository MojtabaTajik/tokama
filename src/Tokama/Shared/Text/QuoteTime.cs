using System.Globalization;
using System.Text.Json;
using Tokama.Shared.Ai.Answers;

namespace Tokama.Shared.Text;

/// <summary>Where a quote starts in a video or an episode.</summary>
public static class QuoteTime
{
    /// <summary>What <c>save_texts.segments</c> holds: the offset in the text, in code points, and the second.</summary>
    public static IReadOnlyList<(int Offset, int Seconds)> Starts(string? segments) =>
        segments is null ? [] : [.. JsonSerializer.Deserialize<int[][]>(segments)!.Select(s => (s[0], s[1]))];

    /// <summary>The second of the segment in which the quote's first occurrence starts; null for a text without times.</summary>
    public static int? Find(string text, IReadOnlyList<(int Offset, int Seconds)> starts, string quote)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(starts);
        if (starts.Count == 0)
        {
            return null;
        }

        var at = Utf16Offsets(text, starts);
        bool Found(int from, int to) => QuoteMatcher.QuoteFound("", text[at[from]..at[to]], quote);

        // The fewest segments from the start that hold it, then the fewest of those counted from the end.
        var (no, end) = (0, starts.Count);
        while (end - no > 1)
        {
            var middle = (no + end) / 2;
            (no, end) = Found(0, middle) ? (no, middle) : (middle, end);
        }

        var (start, past) = (0, end);
        while (past - start > 1)
        {
            var middle = (start + past) / 2;
            (start, past) = Found(middle, end) ? (middle, past) : (start, middle);
        }

        return starts[start].Seconds;
    }

    /// <summary>The text cut back into its segments, each with the second where it starts.</summary>
    public static IReadOnlyList<(int Seconds, string Text)> Pieces(string text, IReadOnlyList<(int Offset, int Seconds)> starts)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(starts);
        var at = Utf16Offsets(text, starts);
        return [.. starts.Select((s, i) => (s.Seconds, Text: text[at[i]..at[i + 1]].Trim())).Where(p => p.Text.Length > 0)];
    }

    /// <summary>As a player writes it: 12:34, or 1:02:03.</summary>
    public static string Clock(int seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);

    // Where each segment starts as an index into the string, which counts UTF-16 units.
    private static int[] Utf16Offsets(string text, IReadOnlyList<(int Offset, int Seconds)> starts)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(starts);
        var at = new int[starts.Count + 1];
        var (index, points, next) = (0, 0, 0);
        while (next < starts.Count)
        {
            if (points >= starts[next].Offset || index >= text.Length)
            {
                at[next++] = index;
                continue;
            }

            index += char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 2 : 1;
            points++;
        }

        at[^1] = text.Length;
        return at;
    }
}
