using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Scheduling;
using Tokama.Shared.Secrets;

namespace Tokama.Features.ApiKeys;

public enum KeyPageState
{
    /// <summary>No row: the three steps and the form.</summary>
    NoKey,

    /// <summary>A valid row: the working card.</summary>
    Working,

    /// <summary>A valid row and the replace form.</summary>
    Replace,

    /// <summary>An invalid row: why it stopped and the form.</summary>
    Stopped,

    /// <summary>The confirm step before a delete.</summary>
    ConfirmDelete,
}

/// <summary>The save form. A handler parameter only; never a bound property of the page.</summary>
public sealed class SaveRequest
{
    public string? Key { get; set; }

    public string? Model { get; set; }

    /// <summary>
    /// ASP.NET Core writes every handler argument to the log at Trace level, with <c>ToString()</c>. A plain
    /// <c>string key</c> parameter would put the API key in that line.
    /// </summary>
    public override string ToString() => nameof(SaveRequest);
}

/// <summary>
/// The API key page. The key arrives inside <see cref="SaveRequest"/> only. It is never bound to a property of the
/// page, never rendered back, and leaves this class only through the provider check and the protector.
/// </summary>
[RequestFormLimits(ValueCountLimit = 16, ValueLengthLimit = 4096)]
public sealed partial class IndexModel(
    ApiKeyStore store,
    AiRegistry registry,
    ISecretProtector secrets,
    TimeProvider time,
    ILogger<IndexModel> logger) : PageModel
{
    private static readonly TimeSpan _savedFor = TimeSpan.FromMinutes(5);

    public KeyPageState State { get; private set; }

    public ApiKeyPageData Data { get; private set; } = new(null, null, null, 0, 0);

    public IAiProvider Provider { get; private set; } = null!;

    public ProviderCopyEntry Copy { get; private set; } = null!;

    public DateTimeOffset Now { get; private set; }

    /// <summary>The models the user may pick: enabled ones, the default first.</summary>
    public IReadOnlyList<AiModel> Models { get; private set; } = [];

    /// <summary>The model the form shows as chosen: the last one picked, else the saved one, else the default.</summary>
    public string SelectedModelId { get; private set; } = "";

    public string DefaultModelId => Models[0].Id;

    /// <summary>The text under the key field after a failed save.</summary>
    public string? FieldError { get; private set; }

    /// <summary>Just saved: the redirect after a successful save, not older than five minutes.</summary>
    public bool JustSaved { get; private set; }

    /// <summary>True when the row is valid, so a failed save leaves a working key in use.</summary>
    public bool KeyInUse => Data.Key is { Status: ApiKeyStatus.Valid };

    public string When(DateTimeOffset at) => TimeText.When(at, Now, Data.TimeZone);

    public string? SpendLine => SpendText.Line(Data.SpentThisMonth, Data.SpentLastMonth, Now, Copy.Vendor);

    public string ModelName(string id) => Provider.Models.FirstOrDefault(m => m.Id == id)?.DisplayName ?? id;

    public async Task<IActionResult> OnGetAsync(string? replace, string? delete, string? saved, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
        {
            return BadRequest();
        }

        JustSaved = saved == "1" && Data.Key is { } key && Now - key.CheckedAt <= _savedFor;
        State = Resolve(replace == "1", delete == "1", failedSave: false);
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync([FromForm] SaveRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ModelState.Clear();   // drops the raw form values the binder keeps
        if (!await LoadAsync(ct))
        {
            return BadRequest();
        }

        string modelId;
        if (string.IsNullOrEmpty(request.Model))
        {
            modelId = DefaultModelId;
        }
        else if (Models.Any(m => m.Id == request.Model))
        {
            modelId = request.Model;
        }
        else
        {
            return BadRequest();
        }

        SelectedModelId = modelId;

        var (shapeOk, trimmed) = ApiKeyShape.Check(request.Key);
        if (!shapeOk)
        {
            FieldError = WithCurrentKeyNote("That doesn’t look like an API key. Paste the whole key, with no spaces.");
            return FailedSave();
        }

        var check = await Provider.CheckKeyAsync(trimmed, ct);
        if (check != KeyCheck.Valid)
        {
            LogCheckFailed(logger, check);
            FieldError = WithCurrentKeyNote(check == KeyCheck.Invalid
                ? $"This key was refused by {Copy.Vendor}. Check you copied all of it."
                : $"Couldn’t reach {Copy.Vendor} to check the key. Try again in a minute.");
            return FailedSave();
        }

        var stored = secrets.Protect(SecretNames.ApiKey, trimmed);
        await store.SaveAsync(Provider.Id, modelId, stored, trimmed[^4..], ct);
        LogSaved(logger, Provider.Id, modelId);
        return LocalRedirect("/settings/api-key?saved=1");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        var rows = await store.DeleteAsync(ct);
        LogDeleted(logger, rows);
        return LocalRedirect("/settings/api-key");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (registry.Providers.Count == 0)
        {
            return false;
        }

        Provider = registry.Providers[0];
        Copy = ProviderCopy.For(Provider.Id);
        Models = [.. Provider.Models.Where(m => m.Enabled)];
        if (Models.Count == 0)
        {
            return false;
        }

        Now = time.GetUtcNow();
        Data = await store.ReadAsync(ct);
        SelectedModelId = Data.Key is { } row && Models.Any(m => m.Id == row.Model) ? row.Model : DefaultModelId;
        return true;
    }

    private PageResult FailedSave()
    {
        State = Resolve(replace: false, delete: false, failedSave: true);
        return Page();
    }

    private KeyPageState Resolve(bool replace, bool delete, bool failedSave)
    {
        if (Data.Key is not { } key)
        {
            return KeyPageState.NoKey;
        }

        if (delete)
        {
            return KeyPageState.ConfirmDelete;
        }

        if (key.Status == ApiKeyStatus.Invalid)
        {
            return KeyPageState.Stopped;
        }

        return replace || failedSave ? KeyPageState.Replace : KeyPageState.Working;
    }

    private string WithCurrentKeyNote(string text) => KeyInUse ? text + " Your current key is still in use." : text;

    [LoggerMessage(Level = LogLevel.Information, Message = "API key saved: provider {Provider}, model {Model}")]
    private static partial void LogSaved(ILogger logger, string provider, string model);

    [LoggerMessage(Level = LogLevel.Information, Message = "API key check: {Outcome}")]
    private static partial void LogCheckFailed(ILogger logger, KeyCheck outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "API key deleted: {Rows} rows")]
    private static partial void LogDeleted(ILogger logger, int rows);
}
