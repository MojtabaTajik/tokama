using System.Text;
using System.Text.RegularExpressions;
using Tokama.Shared.Text;

namespace Tokama.Shared.Interests;

/// <summary>Reads the interests text: topic lines, headings (tabs), the production stack and problems to fix.</summary>
public static partial class InterestsParser
{
    /// <summary>The most headings with topics under them: each is a tab of the digest.</summary>
    public const int MaxTabs = 12;

    /// <summary>A longer heading is cut.</summary>
    public const int MaxTabChars = 40;

    /// <summary>What follows it, on the first line that has it, are the products the reader uses.</summary>
    public const string StackMarker = "Production stack:";

    private const int _keyChars = 32;

    private static readonly HashSet<string> _reservedKeys =
        new(["all", "other", "earlier", "read", "not-picked", "saved"], StringComparer.Ordinal);

    // The closing run of # is removed in code. One regex for both (lazy text, optional closing run) is quadratic
    // on a long line of spaces.
    [GeneratedRegex(@"^#{1,6}[ \t]+(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingLine();

    /// <summary>The heading text without trailing spaces and tabs and without a closing run of #.</summary>
    private static string HeadingText(string rest)
    {
        var text = rest.TrimEnd(' ', '\t');
        var end = text.Length;
        while (end > 0 && text[end - 1] == '#')
        {
            end--;
        }

        // A closing run counts only after a space or tab (CommonMark): "C#" and a heading that is only "###" keep it.
        if (end < text.Length && end > 0 && text[end - 1] is ' ' or '\t')
        {
            text = text[..end].TrimEnd(' ', '\t');
        }

        return text;
    }

    [GeneratedRegex(@"^- \[(high|med|medium|low)\] ([^:\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TopicLine();

    [GeneratedRegex(",|/| and ", RegexOptions.CultureInvariant)]
    private static partial Regex StackSeparators();

    [GeneratedRegex(",| or | and ", RegexOptions.CultureInvariant)]
    private static partial Regex AffectSeparators();

    /// <summary>
    /// True for the vulnerability topic. The digest checks its picks against the user's stack, and lets only a few pass
    /// whose story names nothing from it.
    /// </summary>
    public static bool IsVulnerabilityTopic(string name) =>
        name.Contains("exploited vulnerabilit", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <see cref="Parse"/> takes this one line for a heading or for a topic.</summary>
    public static bool IsHeadingOrTopic(string line) => HeadingLine().IsMatch(line) || TopicLine().IsMatch(line);

    public static ParsedInterests Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var raw = new List<(string Name, string Weight, string? Label)>();
        string? heading = null;
        string? stackLine = null;
        foreach (var line in lines)
        {
            stackLine ??= StackLineTail(line);

            var h = HeadingLine().Match(line);
            if (h.Success)
            {
                var label = HtmlText.CleanText(HeadingText(h.Groups[1].Value), MaxTabChars);
                if (label.Length > 0)
                {
                    heading = label;
                }

                continue;
            }

            var t = TopicLine().Match(line);
            if (!t.Success)
            {
                continue;
            }

            var name = PlainText.Trim(PlainText.Trim(t.Groups[2].Value).TrimEnd('.'));
            if (name.Length == 0)
            {
                continue;
            }

            var weight = t.Groups[1].Value == "medium" ? "med" : t.Groups[1].Value;
            raw.Add((name, weight, heading));
        }

        var (groups, keyByLabel) = BuildGroups(raw);
        var topics = raw
            .Select(r => new InterestTopic(r.Name, r.Weight, r.Label is null ? null : keyByLabel[r.Label]))
            .ToList();
        var stack = StackTerms(stackLine, topics);

        return new ParsedInterests(topics, groups, stack, Problems(topics, groups, stack));
    }

    private static (List<InterestGroup> Groups, Dictionary<string, string> KeyByLabel) BuildGroups(
        List<(string Name, string Weight, string? Label)> raw)
    {
        var groups = new List<InterestGroup>();
        var keyByLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in raw.Select(r => r.Label).OfType<string>())
        {
            if (keyByLabel.ContainsKey(label))
            {
                continue;
            }

            var key = Slug(label);
            if (_reservedKeys.Contains(key))
            {
                key = "t-" + key;
            }

            var baseKey = key;
            for (var n = 2; used.Contains(key); n++)
            {
                var suffix = "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                key = PlainText.Take(baseKey, _keyChars - suffix.Length).TrimEnd('-') + suffix;
            }

            used.Add(key);
            keyByLabel[label] = key;
            groups.Add(new InterestGroup(key, label));
        }

        return (groups, keyByLabel);
    }

    private static string Slug(string label)
    {
        var sb = new StringBuilder();
        var pendingDash = false;
        foreach (var rune in label.ToLowerInvariant().EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                if (pendingDash)
                {
                    sb.Append('-');
                    pendingDash = false;
                }

                sb.Append(rune.ToString());
            }
            else
            {
                pendingDash = sb.Length > 0;
            }
        }

        var key = PlainText.Take(sb.ToString(), _keyChars).TrimEnd('-');
        return key.Length == 0 ? "group" : key;
    }

    private static string? StackLineTail(string line)
    {
        var at = line.IndexOf(StackMarker, StringComparison.Ordinal);
        return at < 0 ? null : line[(at + StackMarker.Length)..];
    }

    private static List<string> StackTerms(string? stackLine, List<InterestTopic> topics)
    {
        var found = new List<string>();
        if (stackLine is not null)
        {
            var s = PlainText.Trim(stackLine);
            if (s.Length > 0)
            {
                s += " ";
                for (var i = 0; i < s.Length - 1; i++)
                {
                    if (s[i] == '.' && PlainText.IsSpace(s[i + 1]))
                    {
                        s = s[..i];
                        break;
                    }
                }

                found.AddRange(StackSeparators().Split(s));
            }
        }

        const string affect = " affect ";
        foreach (var topic in topics)
        {
            var at = topic.Name.IndexOf(affect, StringComparison.Ordinal);
            if (IsVulnerabilityTopic(topic.Name) && at >= 0)
            {
                found.AddRange(AffectSeparators().Split(topic.Name[(at + affect.Length)..]));
            }
        }

        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in found)
        {
            var term = PlainText.Trim(PlainText.Trim(raw).TrimEnd('.'));
            if (term.Length > 0
                && !term.StartsWith("our ", StringComparison.OrdinalIgnoreCase)
                && seen.Add(term))
            {
                terms.Add(term);
            }
        }

        return terms;
    }

    private static List<InterestProblem> Problems(List<InterestTopic> topics, List<InterestGroup> groups, List<string> stack)
    {
        var problems = new List<InterestProblem>();
        if (topics.Count == 0)
        {
            problems.Add(new(InterestProblem.NoTopics, null, "Add at least one topic line, like “- [high] Topic: details”."));
        }

        var firstSpelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var topic in topics)
        {
            if (!firstSpelling.TryAdd(topic.Name, topic.Name) && reported.Add(topic.Name))
            {
                var first = firstSpelling[topic.Name];
                problems.Add(new(InterestProblem.DuplicateTopic, first, $"Topic “{first}” appears twice. Keep one."));
            }
        }

        if (stack.Count == 0 && topics.FirstOrDefault(t => IsVulnerabilityTopic(t.Name)) is { } vulnerability)
        {
            problems.Add(new(InterestProblem.StackMissing, vulnerability.Name,
                $"“{vulnerability.Name}” needs to know what you use. Add a line such as “{StackMarker} iPhone, Windows 11”."));
        }

        if (groups.Count > MaxTabs)
        {
            problems.Add(new(InterestProblem.TooManyTabs, null, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Use at most {MaxTabs} headings above topic lines (found {groups.Count}). Each one becomes a tab on your digest.")));
        }

        return problems;
    }
}
