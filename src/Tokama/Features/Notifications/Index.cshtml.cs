using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Tokama.Features.Notifications.Content;
using Tokama.Features.Notifications.Push;
using Tokama.Shared.Books;
using Tokama.Shared.Data;
using Tokama.Shared.Email;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Web;

namespace Tokama.Features.Notifications;

/// <summary>
/// The card for web push, the mail account and the one email choice. The password arrives inside <see cref="MailForm"/> only: it is never
/// rendered back, and an account is saved only after its test email went out.
/// </summary>
[RequestFormLimits(ValueCountLimit = 24, ValueLengthLimit = 4096)]
public sealed class IndexModel(
    NotificationSettingsStore store, IEnumerable<INextBook> books, TimeProvider time,
    MailAccounts accounts, MailAccountStore writer, IEmailSender sender, PushDeviceStore devices,
    TokamaDbContext db) : PageModel
{
    private const string _route = "/settings/notifications";

    // The card for this device comes first: what is about email lands on the email part.
    private const string _email = _route + "#email";
    private const string _sentFlag = "email.sent";
    private const string _disconnectedFlag = "email.disconnected";
    private const string _booksStoppedFlag = "email.books-stopped";
    private static readonly TimeSpan _savedNoticeLife = TimeSpan.FromMinutes(5);

    private string? _zone;

    /// <summary>A browser posts nothing for an unticked box, so a missing field means off.</summary>
    [BindProperty(Name = "digestReady")]
    public bool DigestReady { get; set; }

    public string? NoticeText { get; private set; }

    internal EmailWords Words { get; private set; } = EmailWords.For(false);

    /// <summary>Null while no account is connected.</summary>
    public MailAccountInfo? Account { get; private set; }

    /// <summary>The open form; null shows the choices with the switch, or the account.</summary>
    public MailFields? Form { get; private set; }

    public Dictionary<string, string> Errors { get; } = [];

    /// <summary>What the card "On this device" shows.</summary>
    public PushPage Push { get; private set; } = null!;

    /// <summary>Why a test email wasn't sent.</summary>
    public string? TestError { get; private set; }

    public bool JustSent { get; private set; }

    public bool Disconnected { get; private set; }

    public bool BooksStopped { get; private set; }

    /// <summary>"Today at 07:00 … Everything is in the app as always. …" while the last email couldn't be sent.</summary>
    public string? Failing { get; private set; }

    public async Task OnGetAsync(string? saved, [FromQuery(Name = "with")] string? choice, string? change, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (MailFormReader.Kind(choice) is { } kind)
        {
            Form = Account?.Kind == kind ? MailFormReader.Fields(Account)
                : new MailFields(kind, To: Account?.ToAddress ?? "", Origin: Account?.SiteAddress ?? "");
        }
        else if (change == "1" && Account is not null)
        {
            Form = MailFormReader.Fields(Account);
        }

        JustSent = Account is not null && TempData[_sentFlag] is true;
        Disconnected = Account is null && TempData[_disconnectedFlag] is true;
        BooksStopped = Disconnected && TempData[_booksStoppedFlag] is true;
        if (Form is null && !JustSent && Account is { LastFailedAt: { } failed } account && MailHealth.IsFailing(account))
        {
            var when = When(failed);
            var retry = await writer.IsTryingAsync(ct) ? "Tokama is still trying." : "Tokama tries again with the next email.";
            Failing = $"{char.ToUpperInvariant(when[0])}{when[1..]} {MailWords.LastFailed(account.LastError)} Everything is in the app as always. {retry}";
        }

        if (saved == "1" && await store.GetAsync(ct) is { } row
            && time.GetUtcNow() - row.UpdatedAt <= _savedNoticeLife)
        {
            NoticeText = row.DigestReady ? Words.On : Words.Off;
        }
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        // A value that is not a bool must not silently save "off".
        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        await store.SaveAsync(DigestReady, ct);
        return LocalRedirect($"{_route}?saved=1#email");
    }

    /// <summary>"Save and send a test email": nothing is written unless the test went out.</summary>
    public async Task<IActionResult> OnPostConnectAsync([FromForm] MailForm request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ModelState.Clear();   // drops the raw form values the binder keeps
        if (MailFormReader.Kind(request.Kind) is not { } kind)
        {
            return BadRequest();
        }

        await LoadAsync(ct);
        Form = MailFormReader.Fields(kind, request);
        if (MailFormReader.Read(kind, request, Account, RequestScheme.Address(Request), Errors) is not { } candidate)
        {
            return Page();
        }

        var server = await writer.ServerAsync(candidate, ct);
        var message = TestMessage(candidate.To, new Uri(candidate.Origin));
        var result = candidate.KeepsPassword
            ? await sender.TestWithStoredPasswordAsync(server, message, ct)
            : await sender.TestAsync(server, message, ct);
        var first = Account is null;
        MailSave? save = result.Outcome == EmailOutcome.Sent ? await writer.SaveAsync(candidate, server, ct) : null;
        if (save == MailSave.Overtaken)
        {
            // The page shows the account that won.
            return LocalRedirect(_email);
        }

        if (save != MailSave.Saved)
        {
            var error = save == MailSave.PasswordNeeded ? EmailErrors.PasswordNeeded : result.ErrorName;
            if (error == EmailErrors.PasswordNeeded)
            {
                Errors["password"] = MailWords.MissingPassword(kind, Account);
            }
            else
            {
                TestError = MailWords.TestFailed(error, kind, candidate.Host, candidate.Port, candidate.From, candidate.To)
                    + " Nothing was saved.";
            }

            return Page();
        }

        if (first)
        {
            await store.SaveAsync(true, ct);
        }

        TempData[_sentFlag] = true;
        return LocalRedirect(_email);
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Account is not { } account)
        {
            return LocalRedirect(_email);
        }

        var result = await sender.SendAsync(TestMessage(account.ToAddress, new Uri(account.SiteAddress)), ct);
        if (result.Outcome == EmailOutcome.Sent)
        {
            TempData[_sentFlag] = true;
            return LocalRedirect(_email);
        }

        TestError = MailWords.TestFailed(
            result.ErrorName, account.Kind, account.Host, account.Port, account.FromAddress, account.ToAddress);
        await LoadAsync(ct);   // the chip and the facts, with this failure
        return Page();
    }

    public async Task<IActionResult> OnPostDisconnectAsync(CancellationToken ct)
    {
        var books = await writer.BooksGoToKindleAsync(ct);
        await writer.DisconnectAsync(ct);
        TempData[_disconnectedFlag] = true;
        if (books)
        {
            TempData[_booksStoppedFlag] = true;
        }

        return LocalRedirect(_email);
    }

    /// <summary>"today at 07:00", in the zone of the reader's schedule.</summary>
    public string When(DateTimeOffset at) => TimeText.When(at, time.GetUtcNow(), _zone);

    private static EmailMessage TestMessage(string to, Uri site)
    {
        var email = TestEmail.For(site);
        // A key of its own each time: a second test must not be taken for a copy of the first.
        return new EmailMessage(
            $"tokama-test-{Guid.NewGuid():N}", to, email.Subject, EmailLayout.Text(email), EmailLayout.Html(email));
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var row = await store.GetAsync(ct);
        DigestReady = row?.DigestReady ?? true;
        Words = EmailWords.For(books.Any() && await store.BookIsOnAsync(ct));
        Account = await accounts.FindAsync(ct);
        _zone = await db.Schedules.Select(s => s.TimeZone).SingleOrDefaultAsync(ct);
        Push = await devices.PageAsync(ct);
    }
}
