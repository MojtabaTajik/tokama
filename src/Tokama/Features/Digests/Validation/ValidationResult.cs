namespace Tokama.Features.Digests.Validation;

/// <summary>
/// The outcome of validating one answer. It holds plain strings and numbers only, never a <c>JsonElement</c>, so the
/// caller can dispose the document right after <see cref="PickValidator.Validate"/>.
/// </summary>
public sealed record ValidationResult(
    IReadOnlyList<AcceptedPick> Picks,
    IReadOnlyDictionary<string, int> Scores,
    IReadOnlyList<Rejection> Rejections,
    IReadOnlyList<ValidationWarning> Warnings,
    string Headline,
    IReadOnlyList<IReadOnlyList<string>> Stories);

/// <param name="Evidence">
/// The model's quotes after <c>CleanText</c>. A quote that ends in an ellipsis was cut at 300 code points; the
/// validator matched the full quote.
/// </param>
/// <param name="AlsoCovered">The other items of the pick's story, set by <see cref="StoryMerge"/>.</param>
/// <param name="UsesPlace">It takes one of the <see cref="PickValidator.MaxExceptional"/> places.</param>
public sealed record AcceptedPick(
    string Id,
    int Rank,
    string Tab,
    string Rule,
    string Weight,
    bool Urgent,
    bool Update,
    string? ExceptionalReason,
    string Summary,
    string Why,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> AlsoCovered,
    bool UsesPlace);

/// <summary>A pick the model must fix. <paramref name="Index"/> is its 0-based position in the raw "picks" array.</summary>
/// <param name="Topic">The interests topic the pick named, when its rule was accepted and something else was not.</param>
/// <param name="UsesPlace">Accepted, it would take one of the <see cref="PickValidator.MaxExceptional"/> places.</param>
public sealed record Rejection(int Index, string ItemId, string Kind, string Message, string? Topic, bool UsesPlace);

/// <summary>A pick that was skipped. It carries no model text, so it is safe to log.</summary>
public sealed record ValidationWarning(int Index, string Kind);

public static class RejectionKinds
{
    public const string TooLittleText = "too_little_text";
    public const string TooManyExceptional = "too_many_exceptional";
    public const string UnknownRule = "unknown_rule";
    public const string NoStackMatch = "no_stack_match";
    public const string NeedsReason = "needs_reason";
    public const string EvidenceCount = "evidence_count";
    public const string ShortQuote = "short_quote";
    public const string QuoteNotFound = "quote_not_found";
}

public static class WarningKinds
{
    public const string BadId = "bad_id";
    public const string UnknownId = "unknown_id";
    public const string DuplicateId = "duplicate_id";
    public const string TooManyPicks = "too_many_picks";
}
