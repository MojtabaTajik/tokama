using Tokama.Shared.Ai;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>Why a try did not start or did not finish, in the reader's words.</summary>
/// <param name="Kind">The notice's kind.</param>
/// <param name="Title">With a title the notice is a banner.</param>
/// <param name="KeyLink">The words of a link to the API key page, which opens in a new tab so that the form stays.</param>
internal sealed record TryNotice(string Kind, string Text, string? Title = null, string? KeyLink = null)
{
    private const string _again = "Your changes are still in the form: press Try it again.";
    private const string _saveKey =
        "Your changes are still in the form: save the key again in a new tab, then come back and press Try it.";

    /// <summary>Null for a refusal that the page shows by itself.</summary>
    public static TryNotice? Of(TryStart refused, QuizWords words) => refused.Kind switch
    {
        TryStartKind.Busy => new("info",
            "A try is already running. Your changes are still in the form: press Try it when it is done."),
        TryStartKind.NothingToTry => new("info",
            "Nothing to try yet: the form holds your saved list. Change something first."),
        TryStartKind.NoKey => Failed(refused.ErrorKind),
        TryStartKind.LimitReached => new("warn",
            $"Tokama runs at most {TryStore.TriesPerDay} tries in 24 hours, and that limit is reached. "
                + $"You can try again {words.When(refused.FreeAt!.Value)}. Your changes are still in the form.",
            "No more tries for now."),
        _ => null,
    };

    public static TryNotice Failed(string? errorKind) => errorKind switch
    {
        AiErrorKinds.NoKey => Key(
            "Tokama has no API key of yours. Your changes are still in the form: add a key in a new tab, then come back and press Try it.",
            "Add your API key in a new tab"),
        AiErrorKinds.KeyInvalid => Key(
            "Anthropic refused your saved API key. Your changes are still in the form: replace the key in a new tab, then come back and press Try it."),
        AiErrorKinds.KeyUnreadable => Key($"Tokama couldn’t read your saved API key. {_saveKey}"),
        AiErrorKinds.ModelUnavailable => Key(
            $"Tokama no longer uses the model your API key was saved with. {_saveKey}"),
        AiErrorKinds.AiOverloaded or AiErrorKinds.Timeout => Run(
            "Anthropic was too busy to answer. Nothing is wrong on your side."),
        AiErrorKinds.AiQuotaExhausted => Run(
            "Your Anthropic account is out of credit or has reached its spending limit. Add credit or raise the limit in the Claude Console."),
        AiErrorKinds.AiPermissionDenied => Run(
            "Your API key works, but Anthropic doesn’t let it use the model Tokama ranks with."),
        AiErrorKinds.AiRateLimited => Run("Anthropic is limiting requests on your API key right now."),
        AiErrorKinds.AiRefused => Run("The model declined to rank these articles."),
        AiErrorKinds.BadModelAnswer or AiErrorKinds.AnswerTruncated => Run(
            "The answer didn’t pass Tokama’s checks, so it was thrown away."),
        AiErrorKinds.Abandoned => Run("Tokama restarted during the try."),
        _ => Run("Something went wrong on Tokama’s side."),
    };

    private static TryNotice Key(string text, string link = "Replace your API key in a new tab") =>
        new("danger", text, "Trying needs a working API key.", link);

    private static TryNotice Run(string what) => new("danger", $"{what} {_again}", "The try didn’t run.");
}
