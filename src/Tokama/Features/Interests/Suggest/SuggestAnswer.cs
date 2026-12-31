using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Tokama.Shared.Ai.Answers;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Interests.Suggest;

/// <summary>
/// The model's answer after the checks. An accepted change becomes text that every digest trusts, and the answer was
/// made from articles that strangers wrote: so a change that does not pass is dropped whole and never repaired.
/// </summary>
internal static class SuggestAnswer
{
    public const int MaxChanges = 5;

    private const int _maxRead = 20;
    private const int _maxName = 60;
    private const int _maxDetails = 300;
    private const int _maxReason = 160;

    /// <param name="saved">The list that the changes are for.</param>
    /// <param name="articles">What was sent: only these may be cited.</param>
    /// <returns>Null when the answer can't be read. An empty list says that nothing is worth changing.</returns>
    public static List<SuggestedChange>? Read(
        string answer, InterestsDocument saved, IReadOnlyList<SuggestArticle> articles)
    {
        JsonDocument json;
        try
        {
            json = AnswerParser.Extract(answer, "suggestions");
        }
        catch (BadModelAnswerException)
        {
            return null;
        }

        using (json)
        {
            var changes = new List<SuggestedChange>();
            var topics = new HashSet<string>(StringComparer.Ordinal);
            var list = saved;
            var entries = JsonText.GetProperty(json.RootElement, "suggestions")!.Value.EnumerateArray();
            foreach (var entry in entries.Take(_maxRead))
            {
                if (entry.ValueKind != JsonValueKind.Object || Change(entry, saved, articles) is not { } change
                    || topics.Contains(TopicTuning.Key(change.Topic))
                    || ListChange.Apply(list, change) is not { } next || !Saves(list, next))
                {
                    continue;
                }

                list = next;
                topics.Add(TopicTuning.Key(change.Topic));
                changes.Add(change);
                if (changes.Count == MaxChanges)
                {
                    break;
                }
            }

            return changes;
        }
    }

    /// <summary>Whether a save takes the changed list as well as it took the list before.</summary>
    private static bool Saves(InterestsDocument before, InterestsDocument after)
    {
        var text = InterestsLayout.Write(after);
        return InterestsLayout.TryRead(text, out _) && Count(after) <= Count(before);

        static int Count(InterestsDocument document)
        {
            var (errors, problems) = InterestsFields.Check(document, InterestsLayout.Write(document));
            return errors.Count + problems.Count;
        }
    }

    private static SuggestedChange? Change(
        JsonElement entry, InterestsDocument saved, IReadOnlyList<SuggestArticle> articles)
    {
        var kind = Text(entry, "change") switch
        {
            "raise" => ChangeKind.Raise,
            "lower" => ChangeKind.Lower,
            "describe" => ChangeKind.Describe,
            "add" => ChangeKind.Add,
            "remove" => (ChangeKind?)ChangeKind.Remove,
            _ => null,
        };
        var name = Text(entry, "topic");
        var reason = HtmlText.CleanText(Text(entry, "reason"), _maxReason);
        if (kind is null || name.Length == 0 || reason.Length == 0 || Unseen(reason) || Cited(entry, articles) is not { } cited)
        {
            return null;
        }

        var key = TopicTuning.Key(name);
        var rows = saved.Tabs
            .SelectMany(t => t.Topics.Where(r => TopicTuning.Key(r.Name) == key).Select(r => (t.Label, Row: r)))
            .ToList();
        var missed = cited.Count(a => !a.Picked && a.Wanted);

        if (kind == ChangeKind.Add)
        {
            var tab = Text(entry, "tab");
            var details = Text(entry, "details");
            return rows.Count == 0 && missed > 0 && saved.Tabs.Any(t => t.Label == tab)
                && Plain(name, _maxName) && Plain(details, _maxDetails)
                    ? new SuggestedChange
                    {
                        Kind = ChangeKind.Add,
                        Topic = name,
                        Tab = tab,
                        NewWeight = "med",
                        NewDetails = details,
                        Reason = reason,
                        Articles = [.. cited.Select(a => a.Position)],
                    }
                    : null;
        }

        // A topic that is there twice has no one row to change.
        if (rows is not [var (label, row)])
        {
            return null;
        }

        bool OfTopic(SuggestArticle a) => a.Topic is { } topic && TopicTuning.Key(topic) == key;
        var change = new SuggestedChange
        {
            Kind = kind.Value,
            Topic = row.Name,
            Tab = label,
            Weight = row.Weight,
            Details = row.Details,
            NewWeight = row.Weight,
            NewDetails = row.Details,
            Reason = reason,
            Articles = [.. cited.Select(a => a.Position)],
        };
        var unwanted = cited.Where(a => a.Picked && !a.Wanted).ToList();

        // The model never chooses a priority: it moves one step.
        switch (kind.Value)
        {
            case ChangeKind.Raise:
                var higher = row.Weight switch { "low" => "med", "med" => "high", _ => null };
                return higher is not null && missed > 0 ? change with { NewWeight = higher } : null;

            case ChangeKind.Lower:
                var lower = row.Weight switch { "high" => "med", "med" => "low", _ => null };
                var mine = articles.Where(a => a.Picked && OfTopic(a)).ToList();
                return lower is not null && unwanted.Exists(OfTopic)
                    && mine.Count(a => !a.Wanted) > mine.Count(a => a.Wanted)
                        ? change with { NewWeight = lower }
                        : null;

            case ChangeKind.Remove:
                return unwanted.Count(OfTopic) >= 2 && !articles.Any(a => a.Picked && a.Wanted && OfTopic(a))
                    ? change with { NewWeight = "", NewDetails = "" }
                    : null;

            default:
                var text = Text(entry, "details");
                return text.Length > 0 && text != row.Details && Plain(text, _maxDetails)
                    && (missed > 0 || unwanted.Count > 0) && unwanted.TrueForAll(OfTopic)
                    ? change with { NewDetails = text }
                    : null;
        }
    }

    /// <summary>The cited articles, each once. Null when there is none or one of them was not sent.</summary>
    private static List<SuggestArticle>? Cited(JsonElement entry, IReadOnlyList<SuggestArticle> articles)
    {
        if (JsonText.GetProperty(entry, "articles") is not { ValueKind: JsonValueKind.Array } ids)
        {
            return null;
        }

        var cited = new List<SuggestArticle>();
        foreach (var id in ids.EnumerateArray())
        {
            var article = id.ValueKind == JsonValueKind.String
                ? articles.FirstOrDefault(a => a.Position.ToString(CultureInfo.InvariantCulture) == id.GetString())
                : null;
            if (article is null)
            {
                return null;
            }

            if (!cited.Contains(article))
            {
                cited.Add(article);
            }
        }

        return cited.Count == 0 ? null : cited;
    }

    /// <summary>A short line of plain words: nothing hidden in it, no markup and no address.</summary>
    private static bool Plain(string value, int limit) =>
        PlainText.Length(value) <= limit
        && HtmlText.CleanText(value, int.MaxValue) == value
        && !Unseen(value)
        && value.IndexOfAny(['<', '>']) < 0
        && !value.Contains("://", StringComparison.Ordinal)
        && !value.Contains("www.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a part of it can't be seen on the page, where words could hide: variation selectors, fillers, blank
    /// signs and half a surrogate pair. An emoji that carries a selector goes with them.
    /// </summary>
    private static bool Unseen(string value)
    {
        for (var i = 0; i < value.Length;)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done
                || rune.Value is 0x034F or 0x2800 or 0x3164 or 0xFFA0
                    or (>= 0x115F and <= 0x1160) or (>= 0x17B4 and <= 0x17B5) or (>= 0x180B and <= 0x180F)
                    or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
            {
                return true;
            }

            i += consumed;
        }

        return false;
    }

    private static string Text(JsonElement element, string name) =>
        JsonText.TryGetString(element, name, out var value) ? value : "";
}
