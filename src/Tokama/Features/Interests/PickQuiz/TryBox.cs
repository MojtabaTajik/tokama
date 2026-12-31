using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>A row of the box with the word that says what is the matter with it.</summary>
internal sealed record TryChip(TryRow Row, string Word, string? Tone = null);

/// <summary>What the page that draws the box knows.</summary>
/// <param name="Form">The list the form is drawn with, as a press would post it.</param>
/// <param name="Saved">The saved list; null when none is.</param>
/// <param name="Refused">Why the last press of "Try it" started nothing.</param>
/// <param name="Problem">The page has a result of its own, so the box leaves the focus to it.</param>
internal sealed record TryPage(string Form, string? Saved, TryStart? Refused, bool Problem);

/// <summary>The top of <c>/interests</c>: the quiz's box, and what the tries add to it. Reads only.</summary>
internal sealed record TryBox(QuizState State, QuizWords Words)
{
    /// <summary>Some feature can rank a list that is not saved. Without one the box knows nothing of tries.</summary>
    public bool HasRanking { get; init; }

    /// <summary>Changed interests can be tried on this quiz, so there is a button.</summary>
    public bool Trying { get; init; }

    /// <summary>What a press would cost; null when that can't be said.</summary>
    public decimal? Price { get; init; }

    /// <summary>The finished open try and what it came to. Null when the box shows no result.</summary>
    public (InterestTry Try, TryResult Result)? Outcome { get; init; }

    /// <summary>The form or the saved list is not what the shown result ran.</summary>
    public bool OutOfDate { get; init; }

    /// <summary>Another list is saved by now than the one the shown result compared with.</summary>
    public bool SavedChanged { get; init; }

    /// <summary>The open try, when it failed: the form holds its list, and the box offers to discard it.</summary>
    public long? Failed { get; init; }

    /// <summary>The run of the saved list was made for this try, and it disagrees with the quiz's score.</summary>
    public bool FreshDiffers { get; init; }

    /// <summary>From 3 on, the result warns that a list tuned to the same articles flatters itself.</summary>
    public int Number { get; init; }

    /// <summary>How the saved list did in a run of its own, where it has one.</summary>
    public TryList? Saved { get; init; }

    public TryNotice? Notice { get; init; }

    /// <summary>The page's "Saved" notice already says which list the next digest uses.</summary>
    public bool SaidSaved { get; init; }

    /// <summary>The box is the page's result.</summary>
    public bool Focus { get; init; }

    public static async Task<TryBox> LoadAsync(
        TokamaDbContext db, TryStore store, ITrialRanking? ranking, DateTimeOffset now, TryPage page,
        CancellationToken ct)
    {
        var state = await QuizStore.StateAsync(db, now, ct);
        var box = new TryBox(state, await QuizWords.LoadAsync(db, now, ct)) { HasRanking = ranking is not null };
        if (ranking is null || page.Saved is null || state.Quiz is null || !state.Finished || state.Stale)
        {
            return box;
        }

        var key = await db.ApiKeys.AsNoTracking()
            .Select(k => new { k.Provider, k.Model, k.Status, k.InvalidReason })
            .SingleOrDefaultAsync(ct);
        var runs = await store.RunsAsync(state.Quiz.Id, page.Saved, key?.Provider, key?.Model, ct);

        decimal? price = null;
        if (key is not null)
        {
            // What a try would send, which can be longer than the quiz's stored copy.
            var articles = await db.QuizArticles.AsNoTracking()
                .Where(a => a.QuizId == state.Quiz.Id).OrderBy(a => a.Position).ToListAsync(ct);
            await QuizStore.RefreshAsync(db, articles, ct);
            var request = TryStore.Request(state.Quiz, articles, key.Provider, key.Model, page.Form);
            // Before the saved list has run, a try makes two runs; the second reads what the first cached.
            price = runs.Saved is null
                ? ranking.Estimate(request with { Interests = page.Saved }, promptCached: false)
                    + ranking.Estimate(request, promptCached: true)
                : ranking.Estimate(request, promptCached: false);
        }

        box = box with
        {
            Trying = true,
            Price = price,
            // A stored result shown again made no call, so it is no try to count.
            Number = runs.Open?.CalledAt is null ? 0 : runs.Number,
            Saved = runs.Saved is null ? null : TryList.Of(state.Articles, runs.Saved.Picks),
        };

        var (open, baseline) = (runs.Open, runs.Baseline);
        if (page.Refused is { } refused)
        {
            box = box with { Notice = TryNotice.Of(refused, box.Words) };
        }
        else if (open is { Status: TryStatus.Ok } && baseline is not null)
        {
            var result = TryResult.Of(state.Articles, baseline.Picks, open.Picks);
            var savedChanged = !InterestsLayout.SameList(page.Saved, baseline.Text);
            box = box with
            {
                Outcome = (open, result),
                SavedChanged = savedChanged,
                OutOfDate = savedChanged || !InterestsLayout.SameList(page.Form, open.Text),
                FreshDiffers = baseline.CreatedAt == open.CreatedAt && result.Before.Agreed != state.Agreed,
            };
        }
        else if (open is { Status: TryStatus.Failed })
        {
            // A key notice is over once the saved key is one a run can use again.
            var keyFixed = open.ErrorKind is AiErrorKinds.NoKey or AiErrorKinds.KeyInvalid or AiErrorKinds.KeyUnreadable
                    or AiErrorKinds.ModelUnavailable
                && key is not null && store.KeyError(key.Provider, key.Model, key.Status, key.InvalidReason) is null;
            box = box with { Failed = open.Id, Notice = keyFixed ? null : TryNotice.Failed(open.ErrorKind) };
        }

        return box with { Focus = !page.Problem && (box.Outcome is not null || box.Notice is not null) };
    }
}
