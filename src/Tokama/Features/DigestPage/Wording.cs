using static System.FormattableString;
using static Tokama.Shared.Text.ReadSentence;

namespace Tokama.Features.DigestPage;

/// <summary>The sentences with numbers in them.</summary>
internal static class Wording
{
    public const string Checked =
        "Tokama checked every pick: its topic is on your interests list, and its quote is in the article word for word.";

    public const string CheckedWithExceptional =
        "Tokama checked every pick: its quote is in the article word for word. Its topic is on your interests list, " +
        "unless the pick is marked “Outside your interests”.";

    public const string StillWaiting =
        "Your digest is still waiting to start. Nothing for you to do: Tokama runs it as soon as it can.";

    public static string LeftOutTitle(int dropped) =>
        Invariant($"{Count(dropped, "new article")} {Was(dropped)} left out of this digest");

    public static string LeftOutBody(int inWindow, int considered, int dropped) =>
        Invariant($"Your feeds had {Count(inWindow, "new article")}, more than one digest can rank. ") +
        Invariant($"Tokama ranked {considered}: the newest from each feed. ") +
        Invariant($"The other {dropped} {Was(dropped)} left out and won’t appear in later digests.");

    public static string NotPicked(int count, bool feedback)
    {
        var note = Invariant($"The {Count(count, "article")} Tokama read for this digest and left out.");
        return feedback
            ? note + " If it missed one, press “Should have picked”. Later digests use your answer as a weak hint."
            : note;
    }

    private static string Was(int n) => n == 1 ? "was" : "were";
}
