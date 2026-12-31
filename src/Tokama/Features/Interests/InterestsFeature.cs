using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Interests.Components.TrySpend;
using Tokama.Features.Interests.Components.TuneTopic;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Ai;
using Tokama.Shared.Hosting;
using Tokama.Shared.Web.Slots;

namespace Tokama.Features.Interests;

/// <summary>
/// The interests list: a plain-text file that every digest is ranked against. This slice is the only
/// writer of the <c>interests</c> table; Digests reads the current row itself.
/// </summary>
public sealed class InterestsFeature : IFeature
{
    public void AddServices(FeatureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.AddNavLink("Interests", "/interests", 30, icon: "heart");
        context.AddSlot<TuneTopicViewComponent>(PageSlots.TodayTune);

        // "Try it". The ranking itself comes from another feature, which may be off.
        context.Services.AddAi();
        context.Services.AddScoped<TryStore>();
        context.Services.AddScoped<TryRun>();
        context.AddWorker<TryWorker>();
        // "Suggest changes".
        context.Services.AddScoped<SuggestStore>();
        context.Services.AddScoped<SuggestRun>();
        context.AddWorker<SuggestWorker>();
        context.AddSlot<TrySpendViewComponent>(PageSlots.ApiKeySpend);
    }

    // The page's script asks here before it sends the form: a signed-out reader would lose the typed text.
    // Signed out, /api answers 401.
    public void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/api/interests/session", () => Results.NoContent());
}
