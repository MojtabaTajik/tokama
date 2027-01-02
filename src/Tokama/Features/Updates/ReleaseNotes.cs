using System.Text;
using Tokama.Shared.Versioning;

namespace Tokama.Features.Updates;

internal abstract record NotesInline;

internal sealed record NotesText(string Text) : NotesInline;

internal sealed record NotesCode(string Code) : NotesInline;

internal sealed record NotesStrong(IReadOnlyList<NotesInline> Content) : NotesInline;

internal sealed record NotesLink(string Address, IReadOnlyList<NotesInline> Content) : NotesInline;

internal abstract record NotesBlock;

internal sealed record NotesHeading(bool Sub, IReadOnlyList<NotesInline> Content) : NotesBlock;

internal sealed record NotesParagraph(IReadOnlyList<NotesInline> Content) : NotesBlock;

internal sealed record NotesList(IReadOnlyList<IReadOnlyList<NotesInline>> Items) : NotesBlock;

internal sealed record NotesCodeBlock(string Code) : NotesBlock;

/// <summary>
/// The small part of Markdown that a release's text is shown with: headings, paragraphs, one level of bullets, fenced
/// code, bold, inline code and links to our own pages. Everything else is the text it is. The text is untrusted: the
/// result holds strings only, never markup, and reading it takes time in proportion to its length.
/// </summary>
internal static class ReleaseNotes
{
    /// <summary>The project's own site. The only place in the code that names it.</summary>
    internal const string SiteHost = "tokama.ai";

    internal const string SiteUrl = "https://" + SiteHost;

    private static readonly Uri _repo = new(SourceRepo.Url);

    public static IReadOnlyList<NotesBlock> Parse(string notes)
    {
        var lines = notes.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var blocks = new List<NotesBlock>();
        var paragraph = new List<string>();
        var items = new List<List<string>>();
        var itemGoesOn = false;
        int? topLevel = null;
        // A fence this long or longer has no end further down, so it is not searched for again.
        var noEndFrom = int.MaxValue;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            var text = line.TrimStart();
            var indent = line.Length - text.Length;
            if (text.Length == 0)
            {
                EndParagraph();
                itemGoesOn = false;
                continue;
            }

            var fence = Run(text, 0, '`');
            if (fence >= 3 && fence < noEndFrom && !text.AsSpan(fence).Contains('`'))
            {
                var end = i + 1;
                while (end < lines.Length && !Closes(lines[end], fence))
                {
                    end++;
                }

                if (end < lines.Length)
                {
                    EndParagraph();
                    EndList();
                    var code = lines[(i + 1)..end].Select(l => l[Math.Min(indent, l.Length - l.TrimStart(' ').Length)..]);
                    blocks.Add(new NotesCodeBlock(string.Join('\n', code)));
                    i = end;
                    continue;
                }

                noEndFrom = fence;
            }

            var level = Run(text, 0, '#');
            if (indent <= 3 && level is >= 1 and <= 6 && level < text.Length && text[level] == ' ')
            {
                EndParagraph();
                EndList();
                topLevel ??= level;
                blocks.Add(new NotesHeading(level > topLevel, Inlines(text[level..].TrimStart())));
            }
            else if (text.Length > 2 && text[0] is '-' or '*' or '+' && text[1] == ' ')
            {
                EndParagraph();
                items.Add([text[2..].TrimStart()]);
                itemGoesOn = true;
            }
            else if (itemGoesOn && indent > 0)
            {
                items[^1].Add(text);
            }
            else
            {
                EndList();
                paragraph.Add(text);
            }
        }

        EndParagraph();
        EndList();
        return blocks;

        // A paragraph keeps its line breaks, so that a table, a quote or a numbered list can still be read.
        void EndParagraph()
        {
            if (paragraph.Count > 0)
            {
                EndList();
                blocks.Add(new NotesParagraph(Inlines(string.Join('\n', paragraph))));
                paragraph.Clear();
            }
        }

        void EndList()
        {
            if (items.Count > 0)
            {
                blocks.Add(new NotesList([.. items.Select(item => Inlines(string.Join('\n', item)))]));
                items.Clear();
                itemGoesOn = false;
            }
        }
    }

    /// <summary>
    /// An https address of our repository (<see cref="SourceRepo"/>) or on <see cref="SiteHost"/>, written in its plain form. Anything that
    /// <see cref="Uri"/> would rewrite (upper case in the host, "..", a default port) is not one.
    /// </summary>
    public static bool IsOurs(string address) =>
        address.All(c => c is > ' ' and <= '~' and not '%' and not '\\')
        && Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.AbsoluteUri == address || uri.AbsoluteUri == address + "/")
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
        // Uri sees no user in "https://@host", so the host also has to come straight after the slashes.
        && address.StartsWith("https://" + uri.Host, StringComparison.Ordinal)
        && uri.IsDefaultPort
        && (uri.Host == SiteHost
            || (uri.Host == _repo.Host
                && (uri.AbsolutePath == _repo.AbsolutePath
                    || uri.AbsolutePath.StartsWith(_repo.AbsolutePath + "/", StringComparison.Ordinal))));

    private static bool Closes(string line, int fence)
    {
        var text = line.Trim();
        return text.Length >= fence && Run(text, 0, '`') == text.Length;
    }

    private static int Run(string text, int from, char sign)
    {
        var end = from;
        while (end < text.Length && text[end] == sign)
        {
            end++;
        }

        return end - from;
    }

    /// <summary>One pass over the text. A link's label is read once more, without links, so nothing nests deeper.</summary>
    private static List<NotesInline> Inlines(string text, bool links = true)
    {
        var codeEnds = CodeEnds(text);
        var brackets = Next(text, c => c is '[' or ']');
        var stops = Next(text, c => c is '(' or ')' || char.IsWhiteSpace(c));
        var result = new List<NotesInline>();
        var plain = new StringBuilder();
        var bold = -1; // where in the result the open "**" stands

        for (var i = 0; i < text.Length;)
        {
            var sign = text[i];
            if (sign is '`' or '*')
            {
                var length = Run(text, i, sign);
                if (sign == '`' && codeEnds.TryGetValue(i, out var end))
                {
                    EndText();
                    var code = text[(i + length)..end];
                    result.Add(new NotesCode(code is [' ', .., ' '] ? code[1..^1] : code));
                    i = end + length;
                }
                else if (sign == '*' && length == 2)
                {
                    EndText();
                    if (bold >= 0 && result.Count > bold + 1 && !char.IsWhiteSpace(text[i - 1]))
                    {
                        var content = result[(bold + 1)..];
                        result.RemoveRange(bold, result.Count - bold);
                        result.Add(new NotesStrong(content));
                        bold = -1;
                    }
                    else
                    {
                        if (i + 2 < text.Length && !char.IsWhiteSpace(text[i + 2]))
                        {
                            bold = result.Count;
                        }

                        result.Add(new NotesText("**"));
                    }

                    i += length;
                }
                else
                {
                    plain.Append(sign, length);
                    i += length;
                }
            }
            else if (links && sign == '!' && TryLink(i + 1, out _, out _, out var after))
            {
                // An image stays as it is written.
                plain.Append(text, i, after - i);
                i = after;
            }
            else if (links && TryLink(i, out var label, out var address, out var next))
            {
                EndText();
                var content = Inlines(label, links: false);
                if (IsOurs(address))
                {
                    result.Add(new NotesLink(address, content));
                }
                else if (label == address)
                {
                    result.Add(new NotesText(address));
                }
                else
                {
                    // Where it would lead is part of the text, so that nobody is misled by the label.
                    result.AddRange(content);
                    result.Add(new NotesText($" ({address})"));
                }

                i = next;
            }
            else
            {
                plain.Append(sign);
                i++;
            }
        }

        EndText();
        return result;

        void EndText()
        {
            if (plain.Length > 0)
            {
                result.Add(new NotesText(plain.ToString()));
                plain.Clear();
            }
        }

        // [label](address): no bracket in the label, no space or parenthesis in the address.
        bool TryLink(int start, out string label, out string address, out int after)
        {
            label = address = "";
            after = 0;
            if (start >= text.Length || text[start] != '[')
            {
                return false;
            }

            var close = brackets[start + 1];
            if (close == start + 1 || close + 1 >= text.Length || text[close] != ']' || text[close + 1] != '(')
            {
                return false;
            }

            var stop = stops[close + 2];
            if (stop == close + 2 || stop >= text.Length || text[stop] != ')')
            {
                return false;
            }

            (label, address, after) = (text[(start + 1)..close], text[(close + 2)..stop], stop + 1);
            return true;
        }
    }

    /// <summary>Where each run of backticks that opens code is closed: at the next run of the same length.</summary>
    private static Dictionary<int, int> CodeEnds(string text)
    {
        var runs = new List<(int Start, int Length)>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '`')
            {
                runs.Add((i, Run(text, i, '`')));
                i += runs[^1].Length - 1;
            }
        }

        var ends = new Dictionary<int, int>();
        var later = new Dictionary<int, int>();
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            var (start, length) = runs[i];
            if (later.TryGetValue(length, out var end))
            {
                ends[start] = end;
            }

            later[length] = start;
        }

        return ends;
    }

    /// <summary>For each place in the text, the first place from there on with such a sign; the length if none.</summary>
    private static int[] Next(string text, Func<char, bool> wanted)
    {
        var next = new int[text.Length + 1];
        next[text.Length] = text.Length;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            next[i] = wanted(text[i]) ? i : next[i + 1];
        }

        return next;
    }
}
