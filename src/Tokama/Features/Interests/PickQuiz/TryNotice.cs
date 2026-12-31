using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Ai;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>Why a try or a request for suggestions did not start or finish, in the reader's words.</summary>
/// <param name="Kind">The notice's kind.</param>
/// <param name="Title">With a title the notice is a banner.</param>
/// <param name="KeyLink">The words of a link to the API key page, which opens in a new tab so that the form stays.</param>
internal sealed record TryNotice(string Kind, string Text, string? Title = null, string? KeyLink = null)
{
    public const string NotInForm = "Your text doesn’t open in the form, so changes can’t be put into it.";

    /// <summary>Null for a refusal that the page shows by itself.</summary>
    public static TryNotice? Of(TryStart refused, QuizWords words, bool suggesting = false) => refused.Kind switch
    {
        TryStartKind.Busy => new("info", suggesting
            ? "A try is running. Your changes are still in the form: press Suggest changes when it is done."
            : "A try is already running. Your changes are still in the form: press Try it when it is done."),
        TryStartKind.Suggesting => new("info", suggesting
            ? "Tokama is already looking for changes. What you typed here is still in the form."
            : "Tokama is looking for changes. Your changes are still in the form: press Try it when it is done."),
        TryStartKind.NotInForm => new("info", NotInForm),
        TryStartKind.NothingToTry => new("info",
            "Nothing to try yet: the form holds your saved list. Change something first."),
        TryStartKind.NoKey => Failed(refused.ErrorKind, suggesting),
        TryStartKind.LimitReached => suggesting
            ? new("warn",
                $"Tokama suggests changes at most {SuggestStore.CallsPerDay} times in 24 hours, and that limit is "
                    + $"reached. You can ask again {words.When(refused.FreeAt!.Value)}.",
                "No more suggestions for now.")
            : new("warn",
                $"Tokama runs at most {TryStore.TriesPerDay} tries in 24 hours, and that limit is reached. "
                    + $"You can try again {words.When(refused.FreeAt!.Value)}. Your changes are still in the form.",
                "No more tries for now."),
        _ => null,
    };

    public static TryNotice Failed(string? errorKind, bool suggesting = false)
    {
        var press = suggesting ? "press Suggest changes" : "press Try it";
        string Then(string fix) => suggesting
            ? $"{char.ToUpperInvariant(fix[0])}{fix[1..]}, then come back and {press}."
            : $"Your changes are still in the form: {fix}, then come back and {press}.";
        TryNotice Key(string what, string fix, string link = "Replace your API key in a new tab") => new(
            "danger", $"{what} {Then(fix)}",
            suggesting ? "Suggesting needs a working API key." : "Trying needs a working API key.", link);
        TryNotice Run(string what) => new(
            "danger",
            what + (suggesting ? " Press Suggest changes again." : " Your changes are still in the form: press Try it again."),
            suggesting ? "The suggestions didn’t come." : "The try didn’t run.");

        return errorKind switch
        {
            AiErrorKinds.NoKey => Key(
                "Tokama has no API key of yours.", "add a key in a new tab", "Add your API key in a new tab"),
            AiErrorKinds.KeyInvalid => Key("Anthropic refused your saved API key.", "replace the key in a new tab"),
            AiErrorKinds.KeyUnreadable => Key(
                "Tokama couldn’t read your saved API key.", "save the key again in a new tab"),
            AiErrorKinds.ModelUnavailable => Key(
                "Tokama no longer uses the model your API key was saved with.", "save the key again in a new tab"),
            AiErrorKinds.AiOverloaded or AiErrorKinds.Timeout => Run(
                "Anthropic was too busy to answer. Nothing is wrong on your side."),
            AiErrorKinds.AiQuotaExhausted => Run(
                "Your Anthropic account is out of credit or has reached its spending limit. Add credit or raise the limit in the Claude Console."),
            AiErrorKinds.AiPermissionDenied => Run(
                "Your API key works, but Anthropic doesn’t let it use the model Tokama ranks with."),
            AiErrorKinds.AiRateLimited => Run("Anthropic is limiting requests on your API key right now."),
            AiErrorKinds.AiRefused => Run(suggesting
                ? "The model declined to look at these articles."
                : "The model declined to rank these articles."),
            AiErrorKinds.BadModelAnswer or AiErrorKinds.AnswerTruncated => Run(
                "The answer didn’t pass Tokama’s checks, so it was thrown away."),
            AiErrorKinds.Abandoned => Run(suggesting
                ? "Tokama restarted while it was looking."
                : "Tokama restarted during the try."),
            _ => Run("Something went wrong on Tokama’s side."),
        };
    }
}
