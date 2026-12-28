using Microsoft.Extensions.Options;
using Tokama.Features.Digests.Run;
using Tokama.Features.Digests.Window;
using Tokama.Shared.Ai;

namespace Tokama.Features.Digests;

/// <summary>The <c>Digests</c> section. The caps default in <see cref="WindowCaps"/>.</summary>
internal sealed record DigestsOptions
{
    public WindowCaps Caps { get; set; } = new();
}

internal sealed class DigestsOptionsValidator(
    IEnumerable<AiProviderRegistration> providers, IOptionsMonitor<AiProviderOptions> providerOptions)
    : IValidateOptions<DigestsOptions>
{
    // The Anthropic adapter refuses MaxOutputTokens above Timeout seconds * 1000 / 30, and one call must leave room in
    // the run's budget.
    private static readonly TimeSpan _minTimeout = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan _maxTimeout = DigestRunner.Budget - TimeSpan.FromMinutes(5);

    public ValidateOptionsResult Validate(string? name, DigestsOptions options)
    {
        var caps = options.Caps;
        var failures = new List<string>();
        Range("Digests:Caps:MaxItems", caps.MaxItems, 1, 2_000);
        Range("Digests:Caps:MaxPerFeed", caps.MaxPerFeed, 1, 1_000);
        Range("Digests:Caps:ExcerptChars", caps.ExcerptChars, 100, 10_000);
        Range("Digests:Caps:ExcerptMinChars", caps.ExcerptMinChars, 50, caps.ExcerptChars);
        Range("Digests:Caps:ExcerptBudgetChars", caps.ExcerptBudgetChars, caps.ExcerptMinChars, 2_000_000);
        Range("Digests:Caps:MinJudgeableChars", caps.MinJudgeableChars, 1, caps.ExcerptMinChars);

        foreach (var provider in providers)
        {
            var settings = providerOptions.Get(provider.Id);
            if (settings.Enabled && (settings.Timeout < _minTimeout || settings.Timeout > _maxTimeout))
            {
                failures.Add($"Ai:Providers:{provider.Id}:Timeout must be between 8 and 10 minutes for digests.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);

        void Range(string setting, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                failures.Add(FormattableString.Invariant($"{setting} must be {min} to {max}."));
            }
        }
    }
}
