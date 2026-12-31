using Microsoft.EntityFrameworkCore;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Interests.Suggest;

/// <summary>A change on the card, with its place in the stored answer and where it stands against the form.</summary>
internal sealed record SuggestRow(
    int Index, SuggestedChange Change, ChangeState State, IReadOnlyList<QuizArticle> From);

/// <summary>What "Suggest changes" adds to the top of <c>/interests</c>. Reads only.</summary>
internal sealed record SuggestBox
{
    /// <summary>There is a button.</summary>
    public bool Offered { get; init; }

    /// <summary>There would be one, had the list not been saved after the check.</summary>
    public bool SavedSince { get; init; }

    /// <summary>What a press would cost; null when that can't be said.</summary>
    public decimal? Price { get; init; }

    /// <summary>How many articles the button would look at.</summary>
    public int Wrong { get; init; }

    /// <summary>The finished answer that still stands. It has a card of its own.</summary>
    public InterestSuggestion? Set { get; init; }

    /// <summary>The changes of <see cref="Set"/> that are not skipped.</summary>
    public IReadOnlyList<SuggestRow> Rows { get; init; } = [];

    /// <summary>The newest request, when it failed and nothing was done since.</summary>
    public string? Failed { get; init; }

    /// <summary>The text on the page doesn't open in the form, so no change can be accepted.</summary>
    public bool NotInForm { get; init; }

    /// <summary>The form held something unsaved at the press, and that is what it shows now.</summary>
    public bool Kept { get; init; }

    public static async Task<SuggestBox> LoadAsync(
        TokamaDbContext db, SuggestStore store, QuizState state, TryPage page, InterestTry? ownRun,
        (string Provider, string Model)? key, CancellationToken ct)
    {
        var quiz = state.Quiz!;
        var saved = page.Saved!;
        var box = new SuggestBox();
        var latest = await SuggestStore.LatestAsync(db, quiz.Id, saved, ct);
        var open = latest is { ClosedAt: null, Status: not TryStatus.Queued } ? latest : null;
        box = box with { Kept = open is not null && !InterestsLayout.SameList(open.FormText, saved) };

        if (latest is { Status: TryStatus.Ok } && SuggestStore.SameAnswers(latest, state.Articles))
        {
            var byPlace = state.Articles.ToDictionary(a => a.Position);
            return box with
            {
                Set = latest,
                NotInForm = page.Document is null,
                Wrong = latest.Articles.Count(a => a.Picked != a.Wanted),
                Rows =
                [
                    .. latest.Changes.Index().Where(c => !c.Item.Skipped).Select(c => new SuggestRow(
                        c.Index,
                        c.Item,
                        page.Document is null ? ChangeState.NoLongerFits : ListChange.State(page.Document, c.Item),
                        [.. c.Item.Articles.Where(byPlace.ContainsKey).Select(p => byPlace[p])])),
                ],
            };
        }

        box = box with { Failed = open is { Status: TryStatus.Failed } ? open.ErrorKind : null };
        if (SuggestBasis.Of(quiz, state.Articles, saved, page.SavedAt, ownRun) is not { Wrong: > 0 } basis)
        {
            return box;
        }

        if (!basis.Offered)
        {
            return box with { SavedSince = true };
        }

        decimal? price = null;
        if (key is var (provider, model))
        {
            // What a press would send, which can be longer than the quiz's stored copy.
            var articles = await db.QuizArticles.AsNoTracking()
                .Where(a => a.QuizId == quiz.Id).OrderBy(a => a.Position).ToListAsync(ct);
            await QuizStore.RefreshAsync(db, articles, ct);
            price = store.Price(provider, model, SuggestPrompt.BuildUser(saved, articles, basis.Articles));
        }

        return box with { Offered = true, Wrong = basis.Wrong, Price = price };
    }
}

/// <summary>A change in the reader's words. What would enter the list is always shown whole.</summary>
/// <param name="Before">The words that would go.</param>
/// <param name="After">The words that would come, where the title does not hold them.</param>
internal sealed record ChangeWords(string Title, string? Before = null, string? After = null)
{
    public static ChangeWords Of(SuggestedChange change)
    {
        var name = change.Topic;
        static string? Quoted(string label, string words) => words.Length == 0 ? null : $"{label}: “{words}”";
        switch (change.Kind)
        {
            case ChangeKind.Add:
                return new($"New topic in {change.Tab}: {name}, {Word(change.NewWeight)}",
                    After: Quoted("What you want from it", change.NewDetails));
            case ChangeKind.Remove:
                return new($"Remove {name} from {change.Tab}", Quoted("What you wanted from it", change.Details));
            case ChangeKind.Describe:
                var (old, next) = (change.Details, change.NewDetails);
                // Only words added at the end are named alone: a word made longer is not.
                if (next.StartsWith(old, StringComparison.Ordinal)
                    && (old.Length == 0 || next[old.Length] is ' ' or ',' or ';' or '.')
                    && next[old.Length..].TrimStart(' ', ',', ';', '.') is { Length: > 0 } added)
                {
                    return new($"{name}: add “{added}” to what you want");
                }

                return new($"{name}: new words for what you want", Quoted("Now", old), Quoted("New", next));
            default:
                return new($"{name}: {Word(change.Weight)} to {Word(change.NewWeight)}");
        }
    }

    private static string Word(string weight) => weight == "med" ? "medium" : weight;
}
