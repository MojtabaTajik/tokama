using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Interests.Suggest;

/// <summary>Where a suggested change stands against the form as it is now.</summary>
internal enum ChangeState
{
    Fits,

    /// <summary>The form holds what the change would make.</summary>
    InForm,

    /// <summary>The topic was edited since, so the change would overwrite that.</summary>
    NoLongerFits,
}

/// <summary>
/// One change to one topic of a form, which may hold unsaved and unfinished rows. It changes what it names and nothing
/// else.
/// </summary>
internal static class ListChange
{
    public static ChangeState State(InterestsDocument document, SuggestedChange change)
    {
        var rows = Rows(document, change.Topic);
        var done = change.Kind switch
        {
            ChangeKind.Remove => rows.Count == 0,
            ChangeKind.Add => rows is [var row] && row.Weight == change.NewWeight && row.Details == change.NewDetails,
            ChangeKind.Describe => rows is [var row] && row.Details == change.NewDetails,
            _ => rows is [var row] && row.Weight == change.NewWeight,
        };

        return done ? ChangeState.InForm : Apply(document, change) is null ? ChangeState.NoLongerFits : ChangeState.Fits;
    }

    /// <returns>The form with the change, or null when it no longer fits.</returns>
    public static InterestsDocument? Apply(InterestsDocument document, SuggestedChange change)
    {
        var rows = Rows(document, change.Topic);
        InterestsDocument changed;
        if (change.Kind == ChangeKind.Add)
        {
            var tabs = document.Tabs.ToList();
            var at = tabs.FindIndex(t => t.Label == change.Tab);
            if (rows.Count > 0 || at < 0 || document.Rows >= InterestsDocument.MaxTopics)
            {
                return null;
            }

            var added = new InterestsTopicRow(change.Topic, change.NewWeight, change.NewDetails);
            tabs[at] = tabs[at] with { Topics = [.. tabs[at].Topics, added] };
            changed = document with { Tabs = tabs };
        }
        else
        {
            if (rows is not [var row])
            {
                return null;
            }

            var to = change.Kind switch
            {
                ChangeKind.Raise or ChangeKind.Lower when row.Weight == change.Weight => row with { Weight = change.NewWeight },
                ChangeKind.Describe when row.Details == change.Details => row with { Details = change.NewDetails },
                ChangeKind.Remove when row.Weight == change.Weight && row.Details == change.Details => null,
                _ => row,
            };
            if (ReferenceEquals(to, row))
            {
                return null;
            }

            changed = document with { Tabs = Replace(document.Tabs, row, to) };
        }

        // A list without a topic, or one that is too long, could not be saved.
        return changed.Tabs.Any(t => t.Topics.Any(r => !r.IsBlank))
            && InterestsInput.CheckStorable(InterestsLayout.Write(changed)).Problems.Count == 0
                ? changed
                : null;
    }

    private static List<InterestsTopicRow> Rows(InterestsDocument document, string topic)
    {
        var key = TopicTuning.Key(topic);
        return [.. document.Tabs.SelectMany(t => t.Topics).Where(r => !r.IsBlank && TopicTuning.Key(r.Name) == key)];
    }

    /// <summary>The tabs with one row changed, or without it and without a tab that it leaves empty.</summary>
    private static List<InterestsTab> Replace(IReadOnlyList<InterestsTab> tabs, InterestsTopicRow row, InterestsTopicRow? to)
    {
        var result = new List<InterestsTab>(tabs.Count);
        foreach (var tab in tabs)
        {
            // By reference: two blank or equal rows must not be taken for one another.
            var topics = tab.Topics.ToList();
            var at = topics.FindIndex(r => ReferenceEquals(r, row));
            if (at < 0)
            {
                result.Add(tab);
            }
            else if (to is not null)
            {
                topics[at] = to;
                result.Add(tab with { Topics = topics });
            }
            else if (topics.Count > 1)
            {
                topics.RemoveAt(at);
                result.Add(tab with { Topics = topics });
            }
        }

        return result;
    }
}
