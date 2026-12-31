using Tokama.Shared.Data.Entities;

namespace Tokama.Features.DigestPage;

/// <summary>The words of an empty state.</summary>
/// <param name="Button">The one main action.</param>
/// <param name="Link">A quieter way next to it.</param>
/// <param name="Marked">The words under the highlighter, after the title.</param>
public sealed record StateCopy(string? Title, string Text, StateAction? Button = null, StateLink? Link = null, string? Marked = null);

/// <param name="Label">The words on the button.</param>
/// <param name="Href">Null posts Run now.</param>
public sealed record StateAction(string Label, string? Href = null);

public sealed record StateLink(string Label, string Href);

/// <summary>
/// The words for a skipped or failed digest. The kinds are the values of <c>digests.error_kind</c> (a stored contract
/// owned by Digests; <c>DigestPageLogicTests</c> fails when one of them has no row here). The kind itself is never shown.
/// </summary>
internal static class StateCopies
{
    // A failed run has no title here: it names the digest, so TodayQuery writes it.
    private const string? _titleFromRun = null;
    private const string _apiKeyPage = "/settings/api-key";

    private static readonly StateAction _tryAgain = new("Try again now");
    private static readonly StateAction _replaceKey = new("Replace your API key", _apiKeyPage);
    private static readonly StateLink _openKeySettings = new("Open API key settings", _apiKeyPage);

    private static readonly StateCopy _ourSide =
        new(_titleFromRun, "Something went wrong on Tokama’s side. Nothing for you to do.", _tryAgain);

    private static readonly StateCopy _busy =
        new(_titleFromRun, "Anthropic was too busy to answer. Nothing is wrong on your side.", _tryAgain);

    private static readonly StateCopy _badAnswer = new(
        _titleFromRun, "The answer didn’t pass Tokama’s checks, so it was thrown away. Nothing is wrong on your side.", _tryAgain);

    private static readonly Dictionary<string, StateCopy> _rows = new(StringComparer.Ordinal)
    {
        ["no_key"] = new(
            "Add your API key to get digests",
            "Tokama ranks your feeds with your own Claude API key, and none is saved.",
            new("Add your API key", _apiKeyPage)),
        ["no_feeds"] = new(
            "Add a feed to get digests", "There’s nothing to rank until you follow at least one feed.", new("Add feeds", "/feeds")),
        ["no_interests"] = new(
            "Tell Tokama what you care about", "Your interests list is empty, so there’s nothing to rank against.",
            new("Write your interests", "/interests")),
        // The text is built from the reader's own numbers (TodayQuery).
        ["no_new_items"] = new("Nothing new since your last digest", ""),
        ["run_limit"] = new(
            "This digest was skipped",
            $"Tokama runs a digest for you at most {Digest.RunsPerDay} times in 24 hours, and that limit is reached. The new articles go into your next digest."),
        ["key_invalid"] = new(_titleFromRun, "Anthropic refused your API key, so nothing was ranked. Digests start again when you replace it.", _replaceKey),
        ["key_unreadable"] = new(_titleFromRun, "Tokama couldn’t read your saved API key. Save it again and you’re back.", _replaceKey),
        ["model_unavailable"] = new(
            _titleFromRun, "Tokama no longer uses the model your API key was saved with. Save your key again and it gets the current one.",
            _replaceKey),
        ["ai_permission_denied"] = new(
            _titleFromRun,
            "Your API key works, but Anthropic doesn’t let it use the model Tokama ranks with. Allow that model for the key in the " +
            "Claude Console. Its name is on your API key page.",
            _tryAgain, _openKeySettings),
        ["ai_quota_exhausted"] = new(
            _titleFromRun,
            "Your Anthropic account is out of credit or has reached its spending limit, so nothing was ranked. Add credit or raise " +
            "the limit in the Claude Console.",
            _tryAgain, _openKeySettings),
        ["ai_refused"] = new(
            _titleFromRun, "The model declined to rank this batch of articles, so nothing was ranked. Nothing is wrong on your side.",
            _tryAgain),
        ["ai_rate_limited"] = new(_titleFromRun, "Anthropic is limiting requests on your API key right now.", _tryAgain),
        ["ai_overloaded"] = _busy,
        ["ai_error"] = _busy,
        ["timeout"] = _busy,
        ["bad_model_answer"] = _badAnswer,
        ["answer_truncated"] = _badAnswer,
        ["window_too_large"] = new(
            _titleFromRun, "There were too many new articles to rank at once.", _tryAgain, new("See your busiest feeds", "/feeds?sort=busy")),
        ["abandoned"] = _ourSide,
        ["stopped_after_abandoned"] = _ourSide,
        ["internal_error"] = _ourSide,
    };

    /// <summary>A key that is saved and no longer works. Not an error kind: the run after the failed one is "no_key".</summary>
    public static StateCopy RefusedKey(ApiKeyInvalidReason? reason) => new(
        "Replace your API key to get digests",
        reason == ApiKeyInvalidReason.Unreadable
            ? "Tokama couldn’t read your saved API key. Save it again and you’re back."
            : "Anthropic refused your saved API key, so Tokama can’t rank your feeds.",
        _replaceKey);

    /// <summary>A kind this page does not know reads as a fault of ours.</summary>
    public static StateCopy For(string? kind) => kind is not null && _rows.TryGetValue(kind, out var row) ? row : _ourSide;
}
