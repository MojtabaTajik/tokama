using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Notifications.Components.MailFailing;
using Tokama.Features.Notifications.Push;
using Tokama.Shared.Email;
using Tokama.Shared.Hosting;
using Tokama.Shared.SafeHttp;
using Tokama.Shared.Web.Components.Nav;
using Tokama.Shared.Web.Slots;

namespace Tokama.Features.Notifications;

/// <summary>
/// Email and web push notifications: the choices on <c>/settings/notifications</c> and the workers that send them.
/// Notifications owns the <c>notifications</c>, <c>notification_settings</c>, <c>mail_account</c>, <c>push_key</c> and
/// <c>push_devices</c> tables.
/// </summary>
public sealed class NotificationsFeature : IFeature
{
    public void AddServices(FeatureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.AddNavLink("Notifications", "/settings/notifications", 30, NavArea.Settings, "bell");
        context.Services.AddScoped<NotificationSettingsStore>();

        context.Services.AddEmail();
        context.Services.AddScoped<MailAccountStore>();
        context.AddSlot<MailFailingViewComponent>(PageSlots.TodayNotice);
        context.Services.AddScoped<NotificationStore>();
        context.Services.AddScoped<NotificationRunner>();
        context.AddWorker<NotificationWorker>();

        context.Services.AddScoped<PushKeys>();
        context.Services.AddScoped<PushDeviceStore>();
        context.Services.AddSafeHttp();
        context.Services.AddSingleton<VapidTokens>();
        context.Services.AddScoped<PushSender>();
        context.Services.AddScoped<PushRunner>();
        context.AddWorker<PushWorker>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) => PushEndpoints.Map(endpoints);
}
