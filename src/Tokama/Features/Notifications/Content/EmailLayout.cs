using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using static Tokama.Features.Notifications.Content.EmailTheme;

namespace Tokama.Features.Notifications.Content;

/// <summary>One email before layout. Every string is plain text; the titles and picks are untrusted.</summary>
internal sealed record Email(
    string Subject, string Title, string Body, IReadOnlyList<string> Picks, string ButtonLabel, Uri Button, string Footer,
    EmailLink? FooterLink = null)
{
    /// <summary>The line an inbox shows after the subject. The paragraph, unless the email says otherwise.</summary>
    public string Preview { get; init; } = Body;

    /// <summary>The button is a plain link: the email asks for nothing.</summary>
    public bool IsLink { get; init; }

    /// <summary>One quiet line under the button.</summary>
    public string? Note { get; init; }

    /// <summary>The link at the end of <see cref="Note"/>.</summary>
    public EmailLink? NoteLink { get; init; }
}

internal sealed record EmailLink(string Label, Uri Url);

/// <summary>The HTML and the plain-text part, with the same words. No image, script, stylesheet or tracking.</summary>
internal static class EmailLayout
{
    public static string Html(Email email)
    {
        var html = new StringBuilder();
        html.Append(CultureInfo.InvariantCulture, $"""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="color-scheme" content="light"><meta name="supported-color-schemes" content="light"><title>{E(email.Subject)}</title></head>
            <body style="margin:0;padding:0;background:{Page};">
            <div style="display:none;max-height:0;overflow:hidden;mso-hide:all;">{E(email.Preview)}</div>
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:{Page};font-family:{Font};">
            <tr><td align="center" style="padding:32px 16px;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:560px;background:{Card};border:1px solid {Border};border-radius:16px;border-collapse:separate;">
            <tr><td align="left" style="padding:32px;">
            <p style="margin:0;font-size:20px;font-weight:700;letter-spacing:-0.02em;color:{Brand};">tokama</p>
            <h1 dir="auto" style="margin:20px 0 0;font-size:24px;line-height:1.25;font-weight:700;letter-spacing:-0.015em;color:{Title};">{E(email.Title)}</h1>
            <p style="margin:20px 0 0;font-size:16px;line-height:1.6;color:{BodyText};">{E(email.Body)}</p>

            """);
        if (email.Picks.Count > 0)
        {
            html.Append("""<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin-top:8px;">""").Append('\n');
            for (var i = 0; i < email.Picks.Count; i++)
            {
                html.Append(CultureInfo.InvariantCulture, $"""
                    <tr><td width="32" valign="top" style="padding-top:12px;font-size:16px;line-height:1.45;font-weight:700;color:{Rank};">{i + 1}</td><td dir="auto" valign="top" style="padding-top:12px;font-size:16px;line-height:1.45;font-weight:600;color:{Title};">{E(email.Picks[i])}</td></tr>

                    """);
            }

            html.Append("</table>\n");
        }

        if (email.IsLink)
        {
            html.Append(CultureInfo.InvariantCulture, $"""
                <p style="margin:20px 0 0;font-size:16px;line-height:1.6;"><a href="{E(email.Button.AbsoluteUri)}" style="color:{EmailTheme.FooterLink};">{E(email.ButtonLabel)}</a></p>

                """);
        }
        else
        {
            html.Append(CultureInfo.InvariantCulture, $"""
                <table role="presentation" cellpadding="0" cellspacing="0" style="margin-top:20px;">
                <tr><td style="border-radius:6px;background:{Button};"><a href="{E(email.Button.AbsoluteUri)}" style="display:inline-block;padding:12px 20px;border-radius:6px;font-size:16px;font-weight:500;color:{ButtonText};text-decoration:none;">{E(email.ButtonLabel)}</a></td></tr>
                </table>

                """);
        }

        if (email is { Note: { } note, NoteLink: { } more })
        {
            html.Append(CultureInfo.InvariantCulture, $"""
                <p style="margin:20px 0 0;font-size:14px;line-height:1.5;color:{EmailTheme.Footer};">{E(note)} <a href="{E(more.Url.AbsoluteUri)}" style="color:{EmailTheme.FooterLink};">{E(more.Label)}</a></p>

                """);
        }

        html.Append(CultureInfo.InvariantCulture, $"""
            </td></tr>
            </table>
            <p style="max-width:560px;margin:16px auto 0;text-align:left;font-size:13px;line-height:1.5;color:{EmailTheme.Footer};">{E(email.Footer)}
            """);
        if (email.FooterLink is { } link)
        {
            html.Append(CultureInfo.InvariantCulture, $""" <a href="{E(link.Url.AbsoluteUri)}" style="color:{EmailTheme.FooterLink};">{E(link.Label)}</a>""");
        }

        return html.Append("</p>\n</td></tr>\n</table>\n</body>\n</html>\n").ToString();
    }

    public static string Text(Email email)
    {
        var text = new StringBuilder();
        text.Append(email.Title).Append("\n\n").Append(email.Body).Append("\n\n");
        for (var i = 0; i < email.Picks.Count; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{i + 1}. {email.Picks[i]}\n");
        }

        if (email.Picks.Count > 0)
        {
            text.Append('\n');
        }

        text.Append(CultureInfo.InvariantCulture, $"{email.ButtonLabel}: {email.Button.AbsoluteUri}\n\n");
        if (email is { Note: { } note, NoteLink: { } more })
        {
            text.Append(CultureInfo.InvariantCulture, $"{note}\n{more.Label}: {more.Url.AbsoluteUri}\n\n");
        }

        text.Append(email.Footer).Append('\n');
        if (email.FooterLink is { } link)
        {
            text.Append(CultureInfo.InvariantCulture, $"{link.Label}: {link.Url.AbsoluteUri}\n");
        }

        return text.ToString();
    }

    /// <summary>The one way a value gets into the HTML.</summary>
    private static string E(string value) => HtmlEncoder.Default.Encode(value);
}
