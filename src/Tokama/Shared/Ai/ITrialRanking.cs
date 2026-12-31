namespace Tokama.Shared.Ai;

/// <summary>One article of a trial ranking, as the model reads it.</summary>
/// <param name="Position">The caller's own number for it. It is not sent.</param>
public sealed record TrialArticle(
    int Position, string Title, string Source, DateTimeOffset Published, string Text, string? Author);

/// <summary>
/// Everything a trial ranking sends. There is no field for what the reader answered or what a digest picked, so none of
/// it can reach the model.
/// </summary>
public sealed record TrialRequest(
    string Provider, string Model, DateOnly Date, string Interests, IReadOnlyList<TrialArticle> Articles);

/// <param name="Topic">The interests topic it was picked under; null when it matched none.</param>
public sealed record TrialPick(int Position, string? Topic);

/// <summary>
/// <paramref name="Picks"/> is null exactly when <paramref name="ErrorKind"/> is set: an <see cref="AiErrorKinds"/>
/// value, or <c>internal_error</c>. <paramref name="Usage"/> is null when no answer came.
/// </summary>
public sealed record TrialOutcome(
    IReadOnlyList<TrialPick>? Picks, string? ErrorKind, AiUsage? Usage, decimal CostUsd);

/// <summary>
/// Ranks a given set of articles against a given interests list, the way a digest does, and stores nothing. Digests
/// implements it; with that feature off there is none. Scoped.
/// </summary>
public interface ITrialRanking
{
    /// <summary>
    /// About what <see cref="RunAsync"/> would cost in USD; null when the model is not offered. An article without
    /// text counts as one of full length. <paramref name="promptCached"/>: a run just before has written the prompt
    /// cache.
    /// </summary>
    decimal? Estimate(TrialRequest request, bool promptCached);

    /// <summary>
    /// Sends one request, and one more only when the provider is busy, as a digest does. A provider failure is in the
    /// outcome; cancellation propagates.
    /// </summary>
    Task<TrialOutcome> RunAsync(TrialRequest request, CancellationToken ct);
}
