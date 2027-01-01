using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Tokama.Features.Saves.Episodes;

/// <summary>
/// Reads a WebVTT or SubRip file into segments. The file is untrusted: speaker tags and markup are removed, and what is
/// left is cleaned like any sent text when it is stored.
/// </summary>
internal static partial class Subtitles
{
    // As the extension merges a video's captions: pieces of about 220 characters, each with the time it begins.
    private const int _pieceLength = 220;
    private const int _maxPieces = 5000;
    private const int _cueLimit = 1000;
    private const int _secondsLimit = 86_400;

    /// <summary>Empty for a file that has no cue, or a WebVTT one without its header.</summary>
    public static List<SaveSegment?> Read(string file, bool webVtt)
    {
        var lines = file.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        if (webVtt && !lines[0].StartsWith("WEBVTT", StringComparison.Ordinal))
        {
            return [];
        }

        var pieces = new List<SaveSegment?>();
        var text = new System.Text.StringBuilder();
        var start = 0;
        // Only the lines under a timing line are text, up to the next empty one: headers, numbers and notes are not.
        int? cue = null;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                cue = null;
            }
            else if (Timing().Match(line) is { Success: true } timing)
            {
                var seconds = (Number(timing, "h") * 3600L) + (Number(timing, "m") * 60) + Number(timing, "s");
                cue = seconds <= _secondsLimit ? (int)seconds : null;
            }
            else if (cue is { } at)
            {
                // Tags first, then entities, so that a written-out "<" stays a character.
                var said = WebUtility.HtmlDecode(Tag().Replace(line, "")).Trim();
                // By position: cutting the rest off a long line again and again would copy it each time.
                for (var from = 0; from < said.Length && pieces.Count < _maxPieces;)
                {
                    var length = Break(said.AsSpan(from));
                    var part = said.AsSpan(from, length).TrimEnd();
                    from += length;
                    while (from < said.Length && char.IsWhiteSpace(said[from]))
                    {
                        from++;
                    }

                    if (text.Length > 0 && text.Length + part.Length + 1 > _pieceLength)
                    {
                        pieces.Add(new SaveSegment(start, text.ToString()));
                        text.Clear();
                    }

                    if (text.Length == 0)
                    {
                        start = at;
                    }
                    else
                    {
                        text.Append(' ');
                    }

                    text.Append(part);
                }

                if (pieces.Count == _maxPieces)
                {
                    return pieces;
                }
            }
        }

        if (text.Length > 0)
        {
            pieces.Add(new SaveSegment(start, text.ToString()));
        }

        return pieces;
    }

    // Where a line that is longer than a piece may be is cut: after its last whole word, and never inside a character.
    private static int Break(ReadOnlySpan<char> said)
    {
        if (said.Length <= _cueLimit)
        {
            return said.Length;
        }

        var space = said[.._cueLimit].LastIndexOf(' ');
        return space > 0 ? space : char.IsHighSurrogate(said[_cueLimit - 1]) ? _cueLimit - 1 : _cueLimit;
    }

    // At most nine digits each, so that no number overflows.
    private static int Number(Match timing, string name) =>
        timing.Groups[name].Success ? int.Parse(timing.Groups[name].Value, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex(@"^\s*(?:(?<h>\d{1,9}):)?(?<m>\d{1,2}):(?<s>\d{2})[.,]\d{1,3}\s+-->", RegexOptions.CultureInvariant)]
    private static partial Regex Timing();

    [GeneratedRegex("<[^<>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}
