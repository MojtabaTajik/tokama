using Tokama.Shared.Data.Entities;
using Tokama.Shared.Email;

namespace Tokama.Features.Notifications;

/// <summary>The fixed sentences of the email part of the Notifications page. A mail server's own words are never shown.</summary>
internal static class MailWords
{
    public const string AddressError = "Enter an email address, such as name@example.com.";
    public const string HostError = "Enter the mail server’s name, such as smtp.example.com.";
    public const string PortError = "Enter the port as a number. Most mail servers use 587.";
    private const string _appPasswordMissing = "Enter the app password.";
    private const string _passwordMissing = "Enter the password too, or leave both empty.";
    public const string UserMissing = "Enter the user name too, or leave both empty.";
    private const string _passwordAgain = "Type the password again, because the server settings or the user name changed.";
    private const string _appPasswordAgain = "Type the app password again, because the address changed.";
    public const string KeepPassword = "Leave it empty to keep the one that is saved.";
    public const string OriginError =
        "Enter the address you open Tokama with, such as http://tokama.local:8080, and nothing after the port.";

    /// <summary>For a failure no other sentence names.</summary>
    public const string Unexpected =
        "Something went wrong in Tokama. Try again in a minute. If it happens again, its log says what.";

    /// <summary>"Again" only on the saved account's own kind of form; elsewhere this password was never typed.</summary>
    public static string MissingPassword(MailKind kind, MailAccountInfo? stored) =>
        stored is { UserName: not null } && stored.Kind == kind
            ? kind == MailKind.Other ? _passwordAgain : _appPasswordAgain
            : kind == MailKind.Other ? _passwordMissing : _appPasswordMissing;

    public static string KindName(MailKind kind) => kind switch
    {
        MailKind.Icloud => "iCloud Mail",
        MailKind.Gmail => "Gmail",
        _ => "Another server",
    };

    /// <summary>Why a test email wasn't sent. <paramref name="kind"/>: iCloud and Gmail name their app password.</summary>
    public static string TestFailed(string? error, MailKind kind, string host, int port, string from, string to) => error switch
    {
        EmailErrors.Unreachable => kind == MailKind.Other
            ? $"Tokama couldn’t reach {host} on port {port}. Check the server name and the port."
            : $"Tokama couldn’t reach {host} on port {port}. Check your network, then try again.",
        EmailErrors.SignInRefused => kind == MailKind.Other
            ? "The mail server refused the sign-in. Check the user name and the password."
            : "The mail server refused the sign-in. Check the address, and use an app password, not your normal one.",
        EmailErrors.NoStartTls =>
            "The mail server didn’t offer encryption the way Tokama asked for it. Under Security, choose “Encrypted from the start”.",
        EmailErrors.Certificate =>
            "The server’s certificate couldn’t be checked, so Tokama sent nothing. A mail server needs a certificate that is valid for its name.",
        EmailErrors.SenderRefused => $"The mail server refused the address {from} as the sender.",
        EmailErrors.RecipientRefused => $"The mail server refused to send to {to}.",
        EmailErrors.Timeout => "The mail server didn’t answer in time. Try again in a minute.",
        EmailErrors.Refused => "The mail server refused the email.",
        EmailErrors.Unclear => "The mail server didn’t confirm the email. It may have arrived anyway.",
        EmailErrors.AddressNotAllowed =>
            "Tokama sent nothing: without encryption it sends only to a mail server on your home network. Choose an encrypted way under Security.",
        EmailErrors.PasswordUnreadable => "Tokama couldn’t read its saved mail password. Enter it again.",
        _ => Unexpected,
    };

    /// <summary>Why the last email couldn't be sent, as it follows the time: "Today at 07:00 …".</summary>
    public static string LastFailed(string? error) => error switch
    {
        EmailErrors.Unreachable => "Tokama couldn’t reach the mail server.",
        EmailErrors.Timeout => "the mail server didn’t answer in time.",
        EmailErrors.SignInRefused => "the mail server refused the sign-in. Press Change and enter the password again.",
        EmailErrors.NoStartTls =>
            "the mail server didn’t offer encryption the way Tokama asked for it. Press Change and choose “Encrypted from the start” under Security.",
        EmailErrors.Certificate => "the mail server’s certificate couldn’t be checked, so Tokama sent nothing.",
        EmailErrors.SenderRefused => "the mail server refused the sender address. Check it under Change.",
        EmailErrors.RecipientRefused => "the mail server refused the address the email goes to. Check it under Change.",
        EmailErrors.Refused => "the mail server refused the email.",
        EmailErrors.Unclear => "the mail server didn’t confirm the email. It may have arrived anyway.",
        EmailErrors.AddressNotAllowed =>
            "Tokama sent nothing: without encryption it sends only to a mail server on your home network. Press Change and choose an encrypted way under Security.",
        EmailErrors.PasswordUnreadable => "Tokama couldn’t read its saved mail password. Press Change and enter it again.",
        _ => "something went wrong in Tokama. Its log says what.",
    };
}
