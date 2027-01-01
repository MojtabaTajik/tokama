using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tokama.Features.Saves.Components.NoteSpend;
using Tokama.Features.Saves.Components.SavedToday;
using Tokama.Features.Saves.DigestNote;
using Tokama.Features.Saves.Episodes;
using Tokama.Shared.Ai;
using Tokama.Shared.Auth;
using Tokama.Shared.Hosting;
using Tokama.Shared.SafeHttp;
using Tokama.Shared.Web;
using Tokama.Shared.Web.Components.Nav;
using Tokama.Shared.Web.Slots;

namespace Tokama.Features.Saves;

/// <summary>
/// "Save to Tokama": the extension's token, the API it saves through and the pages of both. A worker writes the
/// digest's note on each save.
/// </summary>
public sealed class SavesFeature : IFeature
{
    internal const string AddressPolicy = "saves-address";

    public void AddServices(FeatureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        services.AddAi();
        services.AddScoped<SaveNoteRun>();
        services.AddScoped<NoteBudget>();
        context.AddWorker<SaveNoteWorker>();

        context.AddOptions<SavesOptions>();

        // One instance per request for both: the check remembers which token signed the request in.
        services.AddScoped<ExtensionTokens>();
        services.AddScoped<IExtensionTokenCheck>(provider => provider.GetRequiredService<ExtensionTokens>());
        services.AddExtensionTokenAuth();
        services.AddScoped<SaveStore>();
        services.AddSafeHttp();
        services.AddScoped<EpisodeTranscripts>();
        services.AddRateLimiter(AddAddressPolicy);
        services.AddScoped<SavedLibrary>();
        context.AddSlot<SavedTodayViewComponent>(PageSlots.TodaySaved);
        context.AddNavLink("Saved", "/saved", 15, icon: "bookmark");
        context.AddNavLink("Extension", "/settings/extension", 35, NavArea.Settings, "puzzle");
        context.AddSlot<NoteSpendViewComponent>(PageSlots.ApiKeySpend);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) => SaveEndpoints.Map(endpoints);

    // Per client address, so that guessing tokens is slow. The limiter runs before the token is looked up.
    private static void AddAddressPolicy(RateLimiterOptions options) =>
        options.AddPolicy(AddressPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
            ClientAddress.PartitionKey(context.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = context.RequestServices.GetRequiredService<IOptions<SavesOptions>>().Value.RequestsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
}
