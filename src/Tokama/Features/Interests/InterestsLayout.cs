using System.Text;
using System.Text.RegularExpressions;
using Tokama.Shared.Interests;

namespace Tokama.Features.Interests;

/// <summary>
/// The one layout of a list that the form can show. A text opens in the form only when writing what was read from it
/// gives the same text, so the form never drops or changes a line it did not show.
/// </summary>
internal static partial class InterestsLayout
{
    private const string _who = "## Who I am (context for ranking)";
    private const string _topics = "## Topics";
    private const string _skip = "## Skip or downrank";
    private const string _worthReading = "## What makes an item worth reading";
    private const string _preferences = "## Digest preferences";
    private const string _tab = "### ";
    private const string _stack = InterestsParser.StackMarker + " ";

    [GeneratedRegex(@"^- \[(high|med|low)\] ([^:]*)(?:: ?(.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex TopicRow();

    /// <summary>LF line ends, and exactly one at the end.</summary>
    public static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') + "\n";

    /// <summary>Whether two texts are one list: the form writes a typed list in its own layout.</summary>
    public static bool SameList(string a, string b) =>
        Normalize(a) == Normalize(b) || (TryRead(a, out var first) && TryRead(b, out var second) && Write(first) == Write(second));

    /// <summary>Never fails: it also writes a form that is not finished, so that nothing typed is lost as text.</summary>
    public static string Write(InterestsDocument document)
    {
        var text = new StringBuilder();
        void Line(string line) => text.Append(line).Append('\n');
        void Part(string value)
        {
            if (value.Length > 0)
            {
                Line(value);
            }
        }

        Line(_who);
        Part(document.About);
        Part(document.Stack.Length > 0 ? _stack + document.Stack : "");
        Line("");
        Line(_topics);
        Line("");
        foreach (var tab in document.Tabs)
        {
            Line(_tab + tab.Label);
            foreach (var row in tab.Topics.Where(r => !r.IsBlank))
            {
                Line($"- [{row.Weight}] {row.Name}" + (row.Details.Length > 0 ? ": " + row.Details : ""));
            }

            Line("");
        }

        Line(_skip);
        Part(document.Skip);
        Line("");
        Line(_worthReading);
        Part(document.WorthReading);
        Line("");
        Line(_preferences);
        Part(document.Preferences);
        return text.ToString();
    }

    /// <summary>
    /// Reads loosely and lets <see cref="Write"/> judge: whatever was not understood is missing from what it writes.
    /// The length comes first, so the parser never sees a text over the cap.
    /// </summary>
    public static bool TryRead(string text, out InterestsDocument document)
    {
        document = new("", "", [], "", "", "");
        if (InterestsInput.CheckStorable(text).Problems.Count > 0)
        {
            return false;
        }

        var normalized = Normalize(text);
        var lines = normalized[..^1].Split('\n');
        string[] titles = [_who, _topics, _skip, _worthReading, _preferences];
        var at = new int[titles.Length];
        for (var i = 0; i < titles.Length; i++)
        {
            at[i] = Array.IndexOf(lines, titles[i], i == 0 ? 0 : at[i - 1] + 1);
            if (at[i] < 0)
            {
                return false;
            }
        }

        // A section without the empty line that parts it from the next title.
        List<string> Section(int i)
        {
            var end = i + 1 < at.Length ? at[i + 1] : lines.Length;
            var section = lines[(at[i] + 1)..end].ToList();
            if (i + 1 < at.Length && section is [.., ""])
            {
                section.RemoveAt(section.Count - 1);
            }

            return section;
        }

        var about = Section(0);
        var stack = "";
        var marked = about.FindLastIndex(l => l.StartsWith(_stack, StringComparison.Ordinal));
        if (marked >= 0)
        {
            stack = about[marked][_stack.Length..];
            about.RemoveAt(marked);
        }

        var tabs = new List<(string Label, List<InterestsTopicRow> Rows)>();
        foreach (var line in Section(1))
        {
            if (line.StartsWith(_tab, StringComparison.Ordinal))
            {
                tabs.Add((line[_tab.Length..], []));
            }
            else if (tabs.Count > 0 && TopicRow().Match(line) is { Success: true } row)
            {
                tabs[^1].Rows.Add(new(row.Groups[2].Value, row.Groups[1].Value, row.Groups[3].Value));
            }
        }

        var read = new InterestsDocument(
            string.Join('\n', about), stack, [.. tabs.Select(t => new InterestsTab(t.Label, t.Rows))],
            string.Join('\n', Section(2)), string.Join('\n', Section(3)), string.Join('\n', Section(4)));
        if (read.Tabs.Count > InterestsDocument.MaxTabs || read.Rows > InterestsDocument.MaxTopics
            || Write(read) != normalized
            // A value a save would clean, such as a space at a line end, would change without a word.
            || !Same(InterestsFields.Clean(read), read)
            || InterestsFields.Errors(read).Count > 0)
        {
            return false;
        }

        document = read;
        return true;
    }

    /// <summary>Whether two forms hold the same. Records do not compare their lists by content.</summary>
    public static bool Same(InterestsDocument a, InterestsDocument b) =>
        a with { Tabs = [] } == b with { Tabs = [] }
        && a.Tabs.Count == b.Tabs.Count
        && a.Tabs.Zip(b.Tabs).All(t => t.First.Label == t.Second.Label && t.First.Topics.SequenceEqual(t.Second.Topics));

    /// <summary>
    /// A tag's starter topics as a tab. Name and weight are the parser's, because the tag rules allow <c>[medium]</c>
    /// and a full stop after a name.
    /// </summary>
    public static InterestsTab Tab(string label, string topics)
    {
        var rows = new List<InterestsTopicRow>();
        foreach (var line in topics.Split('\n'))
        {
            if (InterestsParser.Parse(line).Topics is [var topic])
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                rows.Add(new(topic.Name, topic.Weight, colon < 0 ? "" : line[(colon + 1)..]));
            }
        }

        return InterestsFields.Clean(new InterestsDocument("", "", [new(label, rows)], "", "", "")).Tabs[0];
    }
}
