using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>
/// One claimed run: at most one ranking, ever. A failure before the call ends the run, and so does one after it.
/// Scoped, one per run.
/// </summary>
internal sealed class TryRun(
    TokamaDbContext db, TryStore store, IEnumerable<ITrialRanking> rankings, ILogger<TryRun> logger)
{
    private const string _internalError = "internal_error";

    /// <returns>False when the end could not be saved.</returns>
    public async Task<bool> RunAsync(WorkClaim claim, CancellationToken stopping)
    {
        TrialOutcome outcome;
        try
        {
            var run = await db.InterestTries.AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == claim.Id && t.LockedUntil == claim.LeaseUntil, stopping);
            if (run is null)
            {
                return true;
            }

            var quiz = await db.Quizzes.AsNoTracking().SingleOrDefaultAsync(q => q.Id == run.QuizId, stopping);
            var articles = await db.QuizArticles.AsNoTracking()
                .Where(a => a.QuizId == run.QuizId).OrderBy(a => a.Position).ToListAsync(stopping);
            // No ranking: the Digests feature is off. No quiz: a new one took its place.
            if (rankings.SingleOrDefault() is not { } ranking || quiz is null || articles.Count == 0)
            {
                outcome = Failed(_internalError);
            }
            else
            {
                var request = TryStore.Request(quiz, articles, run.Provider, run.Model, run.Text);
                if (!await store.MarkCalledAsync(claim, stopping))
                {
                    return true;
                }

                outcome = await ranking.RunAsync(request, stopping);
            }
        }
#pragma warning disable CA1031 // A failure of any kind must end the run.
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
#pragma warning restore CA1031
        {
            Crashed(claim.Id, ex);
            outcome = Failed(_internalError);
        }

        if (outcome.ErrorKind is { } errorKind)
        {
            logger.TryFailed(claim.Id, errorKind);
        }

        // Twice: the model call is long, so the pooled connection may have died meanwhile.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await store.FinishAsync(claim.Id, claim.LeaseUntil, outcome);
                return true;
            }
#pragma warning disable CA1031 // The next pass ends a run that was called and not saved.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Crashed(claim.Id, ex);
            }
        }

        return false;
    }

    private static TrialOutcome Failed(string errorKind) => new(null, errorKind, null, 0);

    // The type and the stack only: a database message can quote the row.
    private void Crashed(long id, Exception ex) => logger.TryCrashed(id, ex.GetType().Name, ex.StackTrace);
}
