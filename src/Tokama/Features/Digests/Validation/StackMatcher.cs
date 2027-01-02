using System.Text;
using Tokama.Shared.Ai.Answers;

namespace Tokama.Features.Digests.Validation;

internal static class StackMatcher
{
    private static readonly string[] _dotnetPrefixes = ["asp", "ado", "vb"];

    /// <summary>
    /// True when <paramref name="term"/> appears in <paramref name="source"/> as a whole word: ".NET" matches
    /// "ASP.NET Core" but not "evil-c2.net". Case does not matter, except for a single capital letter ("R") and a short
    /// word that only starts with one ("Go", up to 3 characters): in lower case those are an everyday letter or word.
    /// <paramref name="source"/> is the raw text.
    /// </summary>
    public static bool NamesTerm(string source, string term)
    {
        if (term.Length == 0)
        {
            return false;
        }

        var comparison = term.Length <= 3 && char.IsUpper(term[0]) && term.Skip(1).All(char.IsLower)
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        Rune.DecodeFromUtf16(term.AsSpan(), out var first, out _);
        var start = 0;
        while (start <= source.Length - term.Length)
        {
            var i = source.IndexOf(term, start, comparison);
            if (i < 0)
            {
                return false;
            }

            start = i + 1;
            var end = i + term.Length;
            if (end > source.Length || QuoteMatcher.WordAt(source, end))
            {
                continue;
            }

            if (TextNorm.IsAlnumRune(first) && i > 0 && PreviousIsAlnum(source, i))
            {
                continue;
            }

            if (term[0] == '.')
            {
                var label = LabelBefore(source, i);
                if (label.Length > 0 && !_dotnetPrefixes.Contains(label.ToLowerInvariant(), StringComparer.Ordinal))
                {
                    continue;
                }

                if (end < source.Length && source[end] == '.' && NextIsAlnum(source, end + 1))
                {
                    continue;
                }
            }

            return true;
        }

        return false;
    }

    private static bool PreviousIsAlnum(string s, int index)
    {
        Rune.DecodeLastFromUtf16(s.AsSpan(0, index), out var rune, out _);
        return TextNorm.IsAlnumRune(rune);
    }

    private static bool NextIsAlnum(string s, int index)
    {
        if (index >= s.Length)
        {
            return false;
        }

        Rune.DecodeFromUtf16(s.AsSpan(index), out var rune, out _);
        return TextNorm.IsAlnumRune(rune);
    }

    /// <summary>The run of word characters and hyphens directly before <paramref name="index"/>.</summary>
    private static string LabelBefore(string s, int index)
    {
        var begin = index;
        while (begin > 0)
        {
            Rune.DecodeLastFromUtf16(s.AsSpan(0, begin), out var rune, out var consumed);
            if (!TextNorm.IsWordRune(rune) && rune.Value != '-')
            {
                break;
            }

            begin -= consumed;
        }

        return s[begin..index];
    }
}
