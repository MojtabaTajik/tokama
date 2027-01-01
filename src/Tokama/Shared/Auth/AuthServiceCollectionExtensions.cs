using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Web;

namespace Tokama.Shared.Auth;

public static class AuthServiceCollectionExtensions
{
    /// <summary>
    /// Cookie sign-in, a deny-by-default authorization policy and antiforgery. The sign-in flow itself is added by
    /// the Auth feature on top of these defaults.
    /// </summary>
    public static IServiceCollection AddTokamaAuth(this IServiceCollection services)
    {
        services.AddAuthentication(AuthSchemes.Cookie)
            .AddCookie(AuthSchemes.Cookie, options =>
            {
                options.Cookie.Name = SchemeCookies.Session;
                options.Cookie.Path = "/";
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // then SchemeCookies
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.LoginPath = "/signin";
                options.ReturnUrlParameter = "returnUrl";
                options.Events.OnRedirectToLogin = ReplyToSignedOut;
            });

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = SchemeCookies.Antiforgery;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // then SchemeCookies
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.HeaderName = "RequestVerificationToken";
        });

        // TempData holds flags and small numbers, never a user's text or an id. One exception: TypedInput holds what was
        // typed and not saved on the schedule page, for one render.
        services.Configure<CookieTempDataProviderOptions>(options =>
        {
            options.Cookie.Name = SchemeCookies.TempData;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // then SchemeCookies
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.IsEssential = true;
        });
        return services;
    }

    /// <summary>
    /// The extension token scheme and its policy. The cookie stays the default scheme. The caller registers
    /// <see cref="IExtensionTokenCheck"/>.
    /// </summary>
    public static IServiceCollection AddExtensionTokenAuth(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ExtensionTokenHandler>(AuthSchemes.ExtensionToken, configureOptions: null);
        services.AddAuthorizationBuilder().AddPolicy(AuthPolicies.ExtensionToken, policy =>
            policy.AddAuthenticationSchemes(AuthSchemes.ExtensionToken).RequireAuthenticatedUser());
        return services;
    }

    // Paths under /api/ get a status code; pages get the usual redirect.
    private static Task ReplyToSignedOut(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        }
        else
        {
            // Relative: the absolute address has the scheme the app sees, which behind an https proxy is http.
            context.Response.Redirect(new Uri(context.RedirectUri).PathAndQuery);
        }

        return Task.CompletedTask;
    }
}
