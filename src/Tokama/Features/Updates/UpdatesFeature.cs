using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.GitHub;
using Tokama.Shared.Hosting;
using Tokama.Shared.Web.Components.Nav;

namespace Tokama.Features.Updates;

/// <summary>
/// Remembers the version that runs and the one before it, asks GitHub for a newer one once a day and after an update, and shows the version
/// or the newer one in the navigation and on <c>/settings/about</c>. It writes the <c>updates</c> and <c>releases</c> tables and no other.
/// </summary>
public sealed class UpdatesFeature : IFeature
{
    public void AddServices(FeatureContext context)
    {
        context.Services.AddGitHubReleases();
        context.Services.AddScoped<UpdateCheck>();
        context.AddWorker<UpdateWorker>();
        context.Services.AddScoped<INavNotice, UpdateNotice>();
        context.AddNavLink("About", AboutModel.Route, 60, NavArea.Settings, "info");
    }
}
