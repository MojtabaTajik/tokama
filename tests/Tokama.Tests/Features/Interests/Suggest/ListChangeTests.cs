using Tokama.Features.Interests;
using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Data.Entities;

namespace Tokama.Tests.Features.Interests.Suggest;

/// <summary>An accepted change touches what it names and nothing else.</summary>
public sealed class ListChangeTests
{
    private static readonly InterestsDocument _form = new(
        "I run.", "",
        [
            new("Running", [new("Shoes", "med", "trail"), new("", "med", "")]),
            new("Home", [new("Heat pumps", "med", "real bills")]),
        ],
        "gift cards", "numbers", "short");

    private static readonly SuggestedChange _raise = new()
    {
        Kind = ChangeKind.Raise,
        Topic = "Shoes",
        Tab = "Running",
        Weight = "med",
        Details = "trail",
        NewWeight = "high",
        NewDetails = "trail",
    };

    private static readonly SuggestedChange _remove = new()
    {
        Kind = ChangeKind.Remove,
        Topic = "Heat pumps",
        Tab = "Home",
        Weight = "med",
        Details = "real bills",
    };

    private static readonly SuggestedChange _add = new()
    {
        Kind = ChangeKind.Add,
        Topic = "Batteries",
        Tab = "Home",
        NewWeight = "med",
    };

    private static string[] Lines(InterestsDocument document) => InterestsLayout.Write(document).Split('\n');

    private static void AssertLines(InterestsDocument after, string[] gone, string[] added)
    {
        Assert.Equal(gone, Lines(_form).Except(Lines(after)));
        Assert.Equal(added, Lines(after).Except(Lines(_form)));
    }

    [Fact]
    public void Raising_changes_one_line()
    {
        var after = ListChange.Apply(_form, _raise)!;

        AssertLines(after, ["- [med] Shoes: trail"], ["- [high] Shoes: trail"]);
        Assert.Equal(3, after.Rows);
        Assert.Equal(ChangeState.InForm, ListChange.State(after, _raise));
        Assert.Equal(ChangeState.Fits, ListChange.State(_form, _raise));
    }

    [Fact]
    public void Adding_puts_the_topic_at_the_end_of_its_tab()
    {
        var after = ListChange.Apply(_form, _add)!;

        AssertLines(after, [], ["- [med] Batteries"]);
        Assert.Equal("Batteries", after.Tabs[1].Topics[^1].Name);
        Assert.Equal(ChangeState.InForm, ListChange.State(after, _add));
    }

    [Fact]
    public void Removing_the_only_topic_of_a_tab_removes_the_tab()
    {
        var after = ListChange.Apply(_form, _remove)!;

        Assert.Equal(["Running"], after.Tabs.Select(t => t.Label));
        AssertLines(after, ["### Home", "- [med] Heat pumps: real bills"], []);
        Assert.Equal(ChangeState.InForm, ListChange.State(after, _remove));
    }

    [Fact]
    public void A_topic_the_reader_edited_since_is_not_overwritten()
    {
        var edited = _form with { Tabs = [new("Running", [new("Shoes", "low", "road")]), _form.Tabs[1]] };
        var describe = _raise with { Kind = ChangeKind.Describe, NewWeight = "med", NewDetails = "trail, grip" };

        Assert.Null(ListChange.Apply(edited, _raise));
        Assert.Null(ListChange.Apply(edited, describe));
        Assert.Equal(ChangeState.NoLongerFits, ListChange.State(edited, _raise));
    }

    [Fact]
    public void A_change_without_its_place_does_not_fit()
    {
        var renamed = _form with { Tabs = [_form.Tabs[0], _form.Tabs[1] with { Label = "House" }] };
        var onlyOne = _form with { Tabs = [_form.Tabs[1]] };

        Assert.Equal(ChangeState.NoLongerFits, ListChange.State(renamed, _add));
        // The last topic of a list stays: a list without one could not be saved.
        Assert.Equal(ChangeState.NoLongerFits, ListChange.State(onlyOne, _remove));
    }
}
