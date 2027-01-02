using System.Text.Json;
using Tokama.Shared.Ai.Answers;
using Tokama.Shared.Interests;
using Tokama.Shared.Text;

namespace Tokama.Features.Digests.Validation;

/// <summary>
/// Checks every pick the model made against the items it was shown and the user's interests. The model's
/// text is never trusted: a pick is accepted only when its item is real, its rule is a topic in the user's file, and
/// every evidence quote is found word for word in the item.
/// </summary>
public static class PickValidator
{
    public const int MaxPicks = 20;

    /// <summary>
    /// The places for picks that code can't tie to the reader's list: "exceptional" ones, and vulnerability picks that
    /// name nothing from the stack. Both kinds share them, in the order of the answer.
    /// </summary>
    public const int MaxExceptional = 2;
    public const int MinReasonChars = 20;
    public const int MaxQuotes = 3;
    public const int MaxStoryItems = 20;
    public const int MaxStoryPicks = 3;
    public const int WhyChars = 200;
    public const int SummaryChars = 400;
    public const int HeadlineChars = 200;
    public const int ReasonChars = 200;
    public const int EvidenceChars = 300;
    public const string Exceptional = "exceptional";
    public const string OtherTab = "other";

    /// <exception cref="BadModelAnswerException">The root is not an object with a <c>picks</c> array.</exception>
    public static ValidationResult Validate(
        JsonDocument answer, IReadOnlyDictionary<string, WindowItem> items, ParsedInterests interests)
    {
        var root = answer.RootElement;
        var picksElement = JsonText.GetProperty(root, "picks");
        if (picksElement is not { ValueKind: JsonValueKind.Array } picks)
        {
            throw new BadModelAnswerException();
        }

        var accepted = new List<AcceptedPick>();
        var acceptedIds = new HashSet<string>(StringComparer.Ordinal);
        var rejections = new List<Rejection>();
        var warnings = new List<ValidationWarning>();
        var exceptionalUsed = 0;
        // For the stack check, before any pick is accepted: a group is counted by every pick that the answer lists.
        var listed = picks.EnumerateArray()
            .Select(p => JsonText.TryGetString(p, "id", out var pickId) ? pickId : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var told = Stories(root, items, listed);

        var n = -1;
        foreach (var pick in picks.EnumerateArray())
        {
            n++;
            if (!JsonText.TryGetString(pick, "id", out var id))
            {
                warnings.Add(new ValidationWarning(n, WarningKinds.BadId));
                continue;
            }

            if (!items.TryGetValue(id, out var item))
            {
                warnings.Add(new ValidationWarning(n, WarningKinds.UnknownId));
                continue;
            }

            if (acceptedIds.Contains(id))
            {
                warnings.Add(new ValidationWarning(n, WarningKinds.DuplicateId));
                continue;
            }

            if (accepted.Count == MaxPicks)
            {
                warnings.Add(new ValidationWarning(n, WarningKinds.TooManyPicks));
                break;
            }

            var story = told.FirstOrDefault(group => group.Contains(id))?.Select(other => items[other]) ?? [item];
            var check = Check(pick, item, story, interests, exceptionalUsed);
            if (check.Problem is { } problem)
            {
                rejections.Add(new Rejection(n, id, problem.Kind, problem.Message, problem.Topic, problem.UsesPlace));
                continue;
            }

            if (check.UsesPlace)
            {
                exceptionalUsed++;
            }

            accepted.Add(Build(pick, id, accepted.Count + 1, check));
            acceptedIds.Add(id);
        }

        var headline = JsonText.TryGetString(root, "headline", out var h) ? HtmlText.CleanText(h, HeadlineChars) : "";
        return new ValidationResult(accepted, Scores(root, items), rejections, warnings, headline, Stories(root, items, acceptedIds));
    }

    private sealed record Problem(string Kind, string Message, string? Topic, bool UsesPlace);

    private sealed record Checked(Problem? Problem, string Weight, string Rule, string Tab, string Reason, bool UsesPlace);

    private static Checked Fail(string kind, string message, string? topic = null, bool usesPlace = false) =>
        new(new Problem(kind, message, topic, usesPlace), "", "", "", "", usesPlace);

    /// <param name="story">Every article of the pick's story, its own included.</param>
    private static Checked Check(
        JsonElement pick, WindowItem item, IEnumerable<WindowItem> story, ParsedInterests interests, int exceptionalUsed)
    {
        if (PlainText.Length(PlainText.Trim(item.Summary)) < Excerpt.MinSourceChars)
        {
            return Fail(RejectionKinds.TooLittleText, "the feed gives too little text to judge it (title only or a teaser)");
        }

        var hasRule = JsonText.TryGetString(pick, "rule", out var rule);
        string weight;
        string ruleName;
        string tab;
        string? matched = null; // the topic the pick named, for a refusal after this point
        var usesPlace = false;
        if (hasRule && rule == Exceptional)
        {
            weight = Exceptional;
            ruleName = Exceptional;
            tab = OtherTab;
            usesPlace = true;
            if (exceptionalUsed >= MaxExceptional)
            {
                return Fail(RejectionKinds.TooManyExceptional,
                    "more than 2 picks that are exceptional or name nothing from your stack");
            }
        }
        else
        {
            var topic = hasRule ? Named(rule, interests.Topics) : null;
            if (topic is null)
            {
                return Fail(RejectionKinds.UnknownRule,
                    $"rule {(hasRule ? $"'{rule}'" : "(missing)")} is not a topic in your interests");
            }

            ruleName = matched = topic.Name;
            weight = topic.Weight;
            tab = topic.GroupKey ?? OtherTab;
            if (InterestsParser.IsVulnerabilityTopic(topic.Name)
                && !story.Any(told => interests.StackTerms.Any(
                    term => StackMatcher.NamesTerm(told.Title + " " + told.Summary, term))))
            {
                // The words are no proof either way ("kernel" for Linux), so a few such picks pass.
                usesPlace = true;
                if (exceptionalUsed >= MaxExceptional)
                {
                    return Fail(RejectionKinds.NoStackMatch,
                        "filed under the vulnerability rule but no article of the story names anything from your stack ("
                        + string.Join(", ", interests.StackTerms) + "), and both places for such picks are taken");
                }
            }
        }

        var reason = "";
        if (weight is "low" or Exceptional)
        {
            var hasReason = JsonText.TryGetString(pick, "exceptional_reason", out var raw);
            reason = hasReason ? HtmlText.CleanText(raw, ReasonChars) : "";
            if (!hasReason || PlainText.Length(reason) < MinReasonChars)
            {
                return Fail(RejectionKinds.NeedsReason,
                    weight == Exceptional
                        ? "an exceptional pick needs an exceptional_reason"
                        : "a low pick needs an exceptional_reason", matched, usesPlace);
            }
        }

        var evidence = JsonText.GetProperty(pick, "evidence");
        if (evidence is not { ValueKind: JsonValueKind.Array } quotes
            || quotes.GetArrayLength() is < 1 or > MaxQuotes)
        {
            return Fail(RejectionKinds.EvidenceCount, "evidence must be a list of 1 to 3 quotes", matched, usesPlace);
        }

        foreach (var quote in quotes.EnumerateArray())
        {
            if (!JsonText.TryGetString(quote, out var q) || !TextNorm.IsEvidenceText(TextNorm.EdgeTrim(q)))
            {
                return Fail(RejectionKinds.ShortQuote, "evidence quotes must be at least 4 words, not only numbers", matched, usesPlace);
            }

            if (!QuoteMatcher.QuoteFound(item.Title, item.Summary, q))
            {
                return Fail(RejectionKinds.QuoteNotFound,
                    "evidence quote not found in the title or summary: '" + PlainText.Take(q, 60) + "'", matched, usesPlace);
            }
        }

        return new Checked(null, weight, ruleName, tab, reason, usesPlace);
    }

    /// <summary>
    /// The topic a pick means by its rule: the one of that name, or else the only one it fits as the whole interest
    /// line ("name: what it covers") or as the start of a name up to a comma. Null when none or several fit.
    /// </summary>
    private static InterestTopic? Named(string rule, IReadOnlyList<InterestTopic> topics)
    {
        static string Key(string text) => TextNorm.Norm(text).TrimEnd('.', ' ');

        var want = Key(rule);
        if (topics.FirstOrDefault(t => Key(t.Name) == want) is { } exact)
        {
            return exact;
        }

        var beforeColon = Key(rule.Split(':')[0]);
        var fits = topics
            .Where(t => Key(t.Name) == beforeColon || Key(t.Name).StartsWith(want + ",", StringComparison.Ordinal))
            .Take(2)
            .ToList();
        return fits.Count == 1 ? fits[0] : null;
    }

    private static AcceptedPick Build(JsonElement pick, string id, int rank, Checked check)
    {
        var evidence = new List<string>();
        foreach (var quote in pick.GetProperty("evidence").EnumerateArray())
        {
            JsonText.TryGetString(quote, out var q);
            evidence.Add(HtmlText.CleanText(q, EvidenceChars));
        }

        return new AcceptedPick(
            id,
            rank,
            check.Tab,
            check.Rule,
            check.Weight,
            Urgent: IsTrue(pick, "urgent"),
            Update: IsTrue(pick, "update"),
            ExceptionalReason: check.Reason.Length == 0 ? OptionalReason(pick) : check.Reason,
            Summary: TextField(pick, "summary", SummaryChars),
            Why: TextField(pick, "why", WhyChars),
            Evidence: evidence,
            AlsoCovered: [],
            UsesPlace: check.UsesPlace);
    }

    private static string? OptionalReason(JsonElement pick)
    {
        var reason = TextField(pick, "exceptional_reason", ReasonChars);
        return reason.Length == 0 ? null : reason;
    }

    private static bool IsTrue(JsonElement pick, string name) =>
        JsonText.GetProperty(pick, name) is { ValueKind: JsonValueKind.True };

    private static string TextField(JsonElement pick, string name, int limit) =>
        JsonText.TryGetString(pick, name, out var value) ? HtmlText.CleanText(value, limit) : "";

    /// <summary>
    /// The groups of <c>stories</c> that can be trusted: a sentence that names the event, and 2 to
    /// <see cref="MaxStoryItems"/> known items, at most <see cref="MaxStoryPicks"/> of them picked. An item in two groups
    /// says that the model was unsure, so neither group counts. The prompt allows one pick of a group, and a large group
    /// would leave one pick of everything. The sentence is not kept.
    /// </summary>
    private static List<IReadOnlyList<string>> Stories(
        JsonElement root, IReadOnlyDictionary<string, WindowItem> items, HashSet<string> picked)
    {
        if (JsonText.GetProperty(root, "stories") is not { ValueKind: JsonValueKind.Array } stories)
        {
            return [];
        }

        var groups = new List<(bool Named, List<string> Ids)>();
        foreach (var story in stories.EnumerateArray())
        {
            if (JsonText.GetProperty(story, "ids") is { ValueKind: JsonValueKind.Array } ids)
            {
                var known = new List<string>();
                foreach (var value in ids.EnumerateArray())
                {
                    if (JsonText.TryGetString(value, out var id) && items.ContainsKey(id) && !known.Contains(id))
                    {
                        known.Add(id);
                    }
                }

                groups.Add((JsonText.TryGetString(story, "event", out var named) && !string.IsNullOrWhiteSpace(named), known));
            }
        }

        var twice = groups.SelectMany(g => g.Ids).GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        return [.. groups.Where(g => g.Named && g.Ids.Count is > 1 and <= MaxStoryItems && g.Ids.Count(picked.Contains) <= MaxStoryPicks
            && !g.Ids.Any(twice.Contains)).Select(g => g.Ids)];
    }

    private static Dictionary<string, int> Scores(JsonElement root, IReadOnlyDictionary<string, WindowItem> items)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (JsonText.GetProperty(root, "scores") is not { ValueKind: JsonValueKind.Object } scores)
        {
            return result;
        }

        // The last value of a duplicated key wins.
        var last = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in scores.EnumerateObject())
        {
            try
            {
                last[property.Name] = property.Value;
            }
            catch (InvalidOperationException)
            {
                // a name with a lone surrogate cannot be an item id
            }
        }

        foreach (var (key, value) in last)
        {
            if (items.ContainsKey(key)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var score)
                && score is >= 1 and <= 5)
            {
                result[key] = score;
            }
        }

        return result;
    }
}
