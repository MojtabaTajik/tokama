using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tokama.Features.Digests.Run;
using Tokama.Features.Digests.RunNow;
using Tokama.Features.Digests.Trial;
using Tokama.Shared.Ai;
using Tokama.Shared.Hosting;

namespace Tokama.Features.Digests;

/// <summary>
/// Builds digests. A worker claims due schedules and ranks each window with the user's own key, which it gets from
/// <c>IApiKeySource</c>. The run-now endpoint asks for a run.
/// </summary>
public sealed class DigestsFeature : IFeature
{
    public void AddServices(FeatureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Services.AddAi();
        context.AddOptions<DigestsOptions>();
        context.Services.AddSingleton<IValidateOptions<DigestsOptions>, DigestsOptionsValidator>();
        context.Services.AddSingleton<DigestRunner>();
        context.Services.AddScoped<DigestRun>();
        context.Services.AddScoped<DigestStore>();
        context.Services.AddScoped<ITrialRanking, TrialRanking>();
        context.AddWorker<DigestWorker>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) => RunNowEndpoint.Map(endpoints);
}
