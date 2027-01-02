namespace Tokama.Features.Digests.Validation;

/// <summary>
/// One pick for each story. It runs when a digest is saved, after the repair rounds: they count picks.
/// </summary>
public static class StoryMerge
{
    /// <summary>
    /// Of the picks of one story the highest stays, and is urgent if any of them is. The other items of the story
    /// become its <see cref="AcceptedPick.AlsoCovered"/>, in the order of the story.
    /// </summary>
    public static ValidationResult Apply(ValidationResult result)
    {
        var picks = result.Picks.ToList();
        foreach (var story in result.Stories)
        {
            var same = picks.Where(p => story.Contains(p.Id)).ToList(); // best first
            if (same.Count > 0)
            {
                picks[picks.IndexOf(same[0])] = same[0] with
                {
                    Urgent = same.Exists(p => p.Urgent),
                    AlsoCovered = [.. story.Where(id => id != same[0].Id)],
                };
                picks.RemoveAll(p => p.Id != same[0].Id && story.Contains(p.Id));
            }
        }

        return result with { Picks = [.. picks.Select((p, i) => p with { Rank = i + 1 })] };
    }
}
