using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Tokama.Features.Digests;
using Tokama.Features.Notifications.Content;
using Tokama.Shared.Books;

namespace Tokama.Tests.Features.Notifications;

public sealed class EmailContentTests
{
    private static readonly Uri _site = new("https://tokama.example");

    private static readonly string[] _seven = ["One", "Two", "Three", "Four", "Five", "Six", "Seven"];

    private static Email Ready(
        string? headline = "A recall to check", int inWindow = 86, int considered = 86, int dropped = 0, int feeds = 8, string[]? titles = null) =>
        Emails.Ready(new ReadyDigest(headline, inWindow, considered, dropped, feeds, titles ?? _seven), _site);

    [Fact]
    public void The_ready_email_shows_three_of_seven_picks()
    {
        var email = Ready();

        Assert.Equal("Tokama read 86 new articles from 8 feeds and picked 7. The top three:", email.Body);
        Assert.Equal(["One", "Two", "Three"], email.Picks);
        Assert.Equal("Read all 7 picks", email.ButtonLabel);
        Assert.Equal("https://tokama.example/today", email.Button.AbsoluteUri);
    }

    [Fact]
    public void With_three_picks_or_fewer_the_button_has_no_number()
    {
        var email = Ready(titles: _seven[..3]);

        Assert.Equal("Tokama read 86 new articles from 8 feeds and picked 3.", email.Body);
        Assert.Equal("Read your digest", email.ButtonLabel);
    }

    [Fact]
    public void The_preview_is_the_shown_titles_or_the_paragraph()
    {
        var problem = Emails.DigestFailed("ai_error", _site);

        Assert.Equal("One · Two · Three", Ready().Preview);
        Assert.Equal("One", Ready(titles: _seven[..1]).Preview);
        Assert.Equal(problem.Body, problem.Preview);
    }

    [Fact]
    public void The_html_starts_with_the_preview_and_says_it_is_light()
    {
        var html = EmailLayout.Html(Ready(titles: ["<script>", "Two"]));

        const string preview = "<div style=\"display:none;max-height:0;overflow:hidden;mso-hide:all;\">&lt;script&gt; &#xB7; Two</div>";
        Assert.Contains(preview, html, StringComparison.Ordinal);
        Assert.True(html.IndexOf(preview, StringComparison.Ordinal) < html.IndexOf(">tokama</p>", StringComparison.Ordinal));
        Assert.Contains(
            "<meta name=\"color-scheme\" content=\"light\"><meta name=\"supported-color-schemes\" content=\"light\">",
            html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public void A_digest_without_a_headline_has_fixed_words(string? headline)
    {
        var email = Ready(headline);

        Assert.Equal("Your Tokama digest is ready", email.Subject);
        Assert.Equal("Your digest is ready", email.Title);
    }

    [Fact]
    public void The_subject_has_no_control_character_and_cuts_a_long_headline()
    {
        var email = Ready("First line\r\nBcc: a@b.test\u0000\u0007\u202E " + new string('x', 30) + " and more words than fit in a subject line");

        Assert.DoesNotContain(email.Subject, c => char.IsControl(c) || c == '\u202E');
        Assert.StartsWith("Your Tokama digest: First line Bcc: a@b.test ", email.Subject, StringComparison.Ordinal);
        Assert.EndsWith("…", email.Subject, StringComparison.Ordinal);
        Assert.EndsWith("subject line", email.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_colour_in_the_html_is_a_colour()
    {
        var values = Regex.Matches(EmailLayout.Html(Ready()), "(?:color|background):([^;\"]*)", RegexOptions.None, TimeSpan.FromSeconds(1))
            .Select(m => m.Groups[1].Value).ToList();

        Assert.Contains("#37352F", values);
        Assert.Contains("#1F5BFF", values); // the button, as in the app
        Assert.All(values, value => Assert.Matches("^#[0-9A-F]{6}$", value));
    }

    [Fact]
    public void Untrusted_text_is_escaped_in_the_html()
    {
        const string nasty = "<script>alert(\"x\")</script> & <a href='https://evil.test'>";
        var email = Ready(nasty, titles: [nasty]);

        var html = EmailLayout.Html(email);

        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<a href='", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt; &amp; ", html, StringComparison.Ordinal);
        Assert.Equal(2, html.Split("<a href=").Length - 1); // the button and the settings link
        Assert.Contains(nasty, WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    [Fact]
    public void A_books_title_is_text_cut_in_the_subject_only()
    {
        const string nasty = "<b>\r\nBcc: x</b> & ";
        var title = nasty + new string('a', 100);

        var email = Emails.BookReady(new ReadyBook(title, 1, 1, ReadyBookKindle.None), _site);
        var html = EmailLayout.Html(email);

        Assert.StartsWith("Your book is ready: <b> Bcc: x</b> & aaa", email.Subject, StringComparison.Ordinal);
        Assert.Equal("Your book is ready: ".Length + 80, email.Subject.Length);
        Assert.EndsWith(new string('a', 100), email.Title, StringComparison.Ordinal);
        Assert.Equal("1 chapter, about 1 minute.", email.Body);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.Equal("Your book is ready", Emails.BookReady(new ReadyBook(" ", 1, 1, ReadyBookKindle.None), _site).Subject);
    }

    [Theory]
    [InlineData(ReadyBookKindle.None, 2, true)]
    [InlineData(ReadyBookKindle.Offer, 3, true)]
    [InlineData(ReadyBookKindle.OnItsWay, 2, false)]
    public void The_book_email_has_a_button_or_a_link_and_the_offer_under_it(ReadyBookKindle kindle, int links, bool button)
    {
        var html = EmailLayout.Html(Emails.BookReady(new ReadyBook("One", 4, 22, kindle), _site));

        Assert.Equal(links, html.Split("<a href=").Length - 1);
        Assert.Equal(button, html.Contains("Download your book</a></td>", StringComparison.Ordinal));
        Assert.Equal(!button, html.Contains(">All your books</a></p>", StringComparison.Ordinal));
        Assert.Equal(kindle == ReadyBookKindle.Offer, html.Contains("https://tokama.example/settings/book?kindle=open", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_error_kind_of_a_digest_has_a_plain_reason()
    {
        var kinds = typeof(DigestErrorKinds).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        var unknown = Emails.DigestFailed("zzz_unknown", _site).Body;

        Assert.StartsWith("Something went wrong on Tokama’s side.", unknown, StringComparison.Ordinal);
        string[] ownFault = ["abandoned", "internal_error", "stopped_after_abandoned"];
        // The skipped kinds and the key kinds never reach this email: see the sending rules.
        string[] never = ["no_key", "no_interests", "no_feeds", "no_new_items", "run_limit", "key_invalid", "key_unreadable"];
        foreach (var kind in kinds.Except(never))
        {
            var body = Emails.DigestFailed(kind, _site).Body;
            Assert.DoesNotContain(kind, body, StringComparison.Ordinal);
            Assert.True(ownFault.Contains(kind) == (body == unknown), $"{kind}: {body}");
        }
    }

    /// <summary>Writes each email as the builder makes it, for a visual review. Not part of a normal run.</summary>
    [Fact(Explicit = true)]
    public async Task EmailPreview()
    {
        var folder = Directory.CreateTempSubdirectory("tokama-emails-").FullName;
        const string headline = "A recall to check before tonight. The rest can wait for coffee.";
        string[] titles =
        [
            "Recall: two popular baby monitors can overheat while charging",
            "What a year of heat-pump bills looks like in a 1930s house",
            "The marathon study everyone shared, read slowly",
            .. _seven[3..],
        ];
        var emails = new Dictionary<string, Email>
        {
            ["ready-7"] = Ready(headline, titles: titles),
            ["ready-2"] = Ready(headline, titles: titles[..2]),
            ["key-refused"] = Emails.KeyInvalid(null, _site),
            ["key-unreadable"] = Emails.KeyInvalid(Tokama.Shared.Data.Entities.ApiKeyInvalidReason.Unreadable, _site),
            ["book"] = Emails.BookReady(new ReadyBook("Warm houses, worn shoes and a slow loaf", 4, 22, ReadyBookKindle.None), _site),
            ["book-offer"] = Emails.BookReady(new ReadyBook("Warm houses, worn shoes and a slow loaf", 4, 22, ReadyBookKindle.Offer), _site),
            ["book-kindle"] = Emails.BookReady(new ReadyBook("Warm houses, worn shoes and a slow loaf", 4, 22, ReadyBookKindle.OnItsWay), _site),
            ["digest-failed"] = Emails.DigestFailed("ai_rate_limited", _site),
        };
        foreach (var (name, email) in emails)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, $"{name}.html"), EmailLayout.Html(email), TestContext.Current.CancellationToken);
        }

        Console.WriteLine($"Email previews: {folder}");
        TestContext.Current.TestOutputHelper?.WriteLine($"Email previews: {folder}");
    }
}
