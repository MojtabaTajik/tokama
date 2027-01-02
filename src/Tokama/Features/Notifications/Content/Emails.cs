using Tokama.Shared.Books;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;
using static System.FormattableString;

namespace Tokama.Features.Notifications.Content;

/// <summary>What the ready email says about one digest.</summary>
/// <param name="Titles">Every pick, in rank order.</param>
/// <param name="Feeds">0 leaves the feeds out: the items they came from are pruned.</param>
internal sealed record ReadyDigest(
    string? Headline, int ItemsInWindow, int ItemsConsidered, int ItemsDropped, int Feeds, IReadOnlyList<string> Titles,
    bool WeeklyBook = false);

/// <summary>
/// The emails. Their wording is decided: change it only on purpose.
/// </summary>
internal static class Emails
{
    /// <summary>Of a digest's headline and of a book's title.</summary>
    private const int _subjectHeadline = 80;
    private const int _shownPicks = 3;

    private const string _bothFooter = "You get an email when a digest or your weekly book is ready.";

    public static Email Ready(ReadyDigest digest, Uri site)
    {
        var headline = HtmlText.CleanText(digest.Headline, int.MaxValue);
        var picks = digest.Titles.Count;
        var more = picks > _shownPicks;

        var read = ReadSentence.Summary(digest.ItemsInWindow, digest.ItemsConsidered, digest.ItemsDropped, digest.Feeds, picks);
        string[] shown = [.. digest.Titles.Take(_shownPicks).Select(title => HtmlText.CleanText(title, int.MaxValue))];

        return new Email(
            headline.Length == 0
                ? "Your Tokama digest is ready"
                : $"Your Tokama digest: {HtmlText.CleanText(headline, _subjectHeadline)}",
            headline.Length == 0 ? "Your digest is ready" : headline,
            more ? $"{read} The top three:" : read,
            shown,
            more ? Invariant($"Read all {picks} picks") : "Read your digest",
            new Uri(site, "/today"),
            digest.WeeklyBook ? _bothFooter : "You get this email each time a digest is ready.",
            SettingsLink(site))
        {
            Preview = string.Join(" · ", shown),
        };
    }

    /// <summary>The book itself is never attached: this goes to the reader's own mailbox.</summary>
    public static Email BookReady(ReadyBook book, Uri site)
    {
        const string ready = "Your book is ready";
        var title = HtmlText.CleanText(book.Title, int.MaxValue);
        var size = $"{ReadSentence.Count(book.Chapters, "chapter")}, about {ReadSentence.Count(book.Minutes, "minute")}.";
        var onItsWay = book.Kindle == ReadyBookKindle.OnItsWay;
        var offer = book.Kindle == ReadyBookKindle.Offer;
        return new Email(
            title.Length == 0 ? ready : $"{ready}: {HtmlText.CleanText(title, _subjectHeadline)}",
            title.Length == 0 ? ready : $"{ready}: {title}",
            onItsWay ? $"{size} It’s on its way to your Kindle." : size,
            [],
            onItsWay ? "All your books" : "Download your book",
            new Uri(site, "/saved/books"),
            _bothFooter,
            SettingsLink(site))
        {
            IsLink = onItsWay,
            Note = offer ? "Read on a Kindle? Tokama can email each new book to it." : null,
            NoteLink = offer ? new EmailLink("Set it up", new Uri(site, "/settings/book?kindle=open")) : null,
        };
    }

    private static EmailLink SettingsLink(Uri site) => new("Email settings", new Uri(site, "/settings/notifications#email"));

    public static Email KeyInvalid(ApiKeyInvalidReason? reason, Uri site)
    {
        var unreadable = reason == ApiKeyInvalidReason.Unreadable;
        var title = unreadable ? "Save your API key again" : "Your API key stopped working";
        return new Email(
            title,
            title,
            unreadable
                ? "Tokama can’t read its stored copy of your API key, so your digests have stopped. Save the key again and they restart with the next scheduled digest."
                : "Anthropic no longer accepts the key Tokama has for you, so your digests have stopped. Save a new key and they start again with the next scheduled digest.",
            [],
            unreadable ? "Save your key again" : "Replace your API key",
            new Uri(site, "/settings/api-key"),
            "Tokama sends this once, because your digests can’t run without a key.");
    }

    public static Email DigestFailed(string? errorKind, Uri site) => new(
        "Your last 3 Tokama digests failed",
        "Your last 3 digests failed",
        FailureReason(errorKind),
        [],
        "Open Tokama",
        new Uri(site, "/today"),
        "Tokama sends this once, and not again until a digest works.");

    /// <summary>
    /// The plain reason for a <c>digests.error_kind</c>. The values belong to Digests, which this slice cannot
    /// reference; a test ties the two together.
    /// </summary>
    private static string FailureReason(string? errorKind) => errorKind switch
    {
        "ai_rate_limited" =>
            "Anthropic is limiting requests on your API key right now. Tokama keeps trying on your schedule. If this goes on, check the limits on your key in the Claude Console.",
        "ai_overloaded" or "ai_error" or "timeout" =>
            "Anthropic had trouble answering. Nothing is wrong on your side, and Tokama keeps trying on your schedule.",
        "ai_quota_exhausted" =>
            "Your Anthropic account is out of credit or has reached its spending limit. Add credit or raise the limit in the Claude Console, and your next scheduled digest will run.",
        "ai_permission_denied" =>
            "Your API key works, but Anthropic doesn’t let it use the model Tokama ranks with. Allow that model for the key in the Claude Console. Its name is on your API key page.",
        "model_unavailable" =>
            "Tokama no longer uses the model your API key was saved with. Save your key again and it gets the current one.",
        "ai_refused" =>
            "The model declined to rank your articles. Nothing is wrong on your side, and Tokama keeps trying on your schedule.",
        "bad_model_answer" or "answer_truncated" =>
            "The model’s answers didn’t pass Tokama’s checks, so Tokama threw them away. Nothing is wrong on your side, and Tokama keeps trying on your schedule.",
        "window_too_large" =>
            "There were too many new articles to rank at once. Tokama keeps trying on your schedule. If this goes on, remove a feed that posts a lot.",
        _ => "Something went wrong on Tokama’s side. There is nothing for you to do. Tokama keeps trying on your schedule.",
    };
}
