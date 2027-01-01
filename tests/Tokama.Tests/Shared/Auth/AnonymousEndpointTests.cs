using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tokama.Shared.Auth;
using Tokama.Shared.Web.Slots;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Shared.Auth;

public sealed class AnonymousEndpointTests(TestDb db) : IClassFixture<TestDb>
{
    /// <summary>Every method and route that is marked anonymous. Add one only on purpose, with a reason.</summary>
    private static readonly string[] _allowAnonymous =
    [
        "GET ",                         // / has no page: it redirects to sign-in or the reader's first page
        "* error/{code:int?}",          // the error page
        "* health",                     // health check
        "* {**path}",                   // the anonymous 404
        "GET styles/{hash}/app.css",    // the style bundle
        "* setup",                      // the first visit: open only while there is no password
        "* signin",                     // sign-in with the password
        "POST theme",                   // theme choice: a per-browser cookie, no account data
    ];

    /// <summary>
    /// Razor page endpoints carry no HTTP method, so the route key cannot tell a new handler from the old ones. The
    /// handlers of every anonymous page are listed here instead; a new one needs a decision. Each entry is
    /// <c>"&lt;HTTP METHOD&gt; &lt;handler name&gt;"</c> as Razor Pages routes it (the name is empty for an unnamed handler).
    /// </summary>
    private static readonly Dictionary<string, string[]> _anonymousPageHandlers = new(StringComparer.Ordinal)
    {
        ["error/{code:int?}"] = [],
        ["setup"] = ["GET ", "POST "],
        ["signin"] = ["GET ", "POST "],
    };

    [global::Xunit.Fact]
    public async Task Anonymous_pages_have_only_the_allow_listed_handlers()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var loader = factory.Services.GetRequiredService<PageLoader>();
        var actual = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var anonymousPages = factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null && e.Metadata.GetMetadata<PageActionDescriptor>() is not null);
        foreach (var endpoint in anonymousPages)
        {
            var page = endpoint.Metadata.GetMetadata<PageActionDescriptor>()!;
            var compiled = page as CompiledPageActionDescriptor ?? await loader.LoadAsync(page, endpoint.Metadata);
            actual.Add(
                endpoint.RoutePattern.RawText!.TrimStart('/'),
                [.. compiled.HandlerMethods
                    .Select(h => $"{h.HttpMethod!.ToUpperInvariant()} {h.Name}")
                    .Order(StringComparer.Ordinal)]);
        }

        global::Xunit.Assert.Equal(_anonymousPageHandlers.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (route, handlers) in _anonymousPageHandlers)
        {
            global::Xunit.Assert.Equal(handlers.Order(StringComparer.Ordinal), actual[route]);
        }
    }

    [global::Xunit.Fact]
    public async Task Anonymous_endpoints_are_the_allow_listed_method_and_route_pairs_and_every_other_one_demands_a_user()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();
        var provider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        global::Xunit.Assert.NotNull(
            factory.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value.FallbackPolicy);
        var fallback = await provider.GetFallbackPolicyAsync();
        global::Xunit.Assert.Contains(fallback!.Requirements, r => r is DenyAnonymousAuthorizationRequirement);

        var endpoints = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();
        var anonymous = endpoints
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(Key)   // no Distinct: a second endpoint on a listed route is a new anonymous endpoint
            .Order(StringComparer.Ordinal)
            .ToList();
        var notDemanding = new List<string>();
        foreach (var endpoint in endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is null))
        {
            var policy = await AuthorizationPolicy.CombineAsync(
                provider,
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            if (policy is not null && !policy.Requirements.OfType<DenyAnonymousAuthorizationRequirement>().Any())
            {
                notDemanding.Add(Key(endpoint));
            }
        }

        global::Xunit.Assert.Equal(_allowAnonymous.Order(StringComparer.Ordinal), anonymous);
        global::Xunit.Assert.True(notDemanding.Count == 0, "Policy without a signed-in user requirement: " + string.Join(", ", notDemanding));
    }

    /// <summary>
    /// The extension's code signs a request in without a claim, so it opens whatever asks for no more than a sign-in.
    /// Only these ask for it; a new one needs a decision.
    /// </summary>
    [global::Xunit.Fact]
    public async Task Only_the_allow_listed_endpoints_accept_the_extensions_code()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();
        var provider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        var accepting = new List<string>();
        foreach (var endpoint in factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>())
        {
            var policy = await AuthorizationPolicy.CombineAsync(
                provider, endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            if (policy?.AuthenticationSchemes.Contains(AuthSchemes.ExtensionToken) == true)
            {
                accepting.Add(Key(endpoint));
            }
        }

        global::Xunit.Assert.Equal(
            ["DELETE api/saves/connection", "DELETE api/saves/{id:long}", "POST api/saves/", "POST api/saves/connection", "POST api/saves/episodes"],
            accepting.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A slot component with <c>signedOutToo</c> is on pages that anybody can open. Add one only on purpose.
    /// </summary>
    [global::Xunit.Fact]
    public async Task Slot_components_for_a_signed_out_request_are_the_allow_listed_ones()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();
        var registry = factory.Services.GetRequiredService<PageSlotRegistry>();

        var forAnybody = PageSlots.All
            .SelectMany(slot => registry.ComponentsFor(slot)
                .Where(component => registry.IsForSignedOutToo(slot, component))
                .Select(component => $"{slot} {component.Name}"))
            .Order(StringComparer.Ordinal);

        global::Xunit.Assert.Equal(["layout.header-end ThemeMenuViewComponent"], forAnybody);
    }

    /// <summary>
    /// A browser sends the session cookie with a request from another site, so an endpoint that changes something must
    /// check the antiforgery token. The one way out is a policy that never looks at that cookie: the sender must then
    /// put a secret in the request, which another site does not have (the extension's token on <c>/api/saves</c>).
    /// </summary>
    [global::Xunit.Fact]
    public async Task Every_endpoint_that_changes_something_checks_the_antiforgery_token_or_never_sees_the_session_cookie()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();
        var provider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var loader = factory.Services.GetRequiredService<PageLoader>();

        var checkedRoutes = new List<string>();
        var missing = new List<string>();
        var pagesThatIgnore = new List<string>();
        foreach (var endpoint in factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            if (endpoint.Metadata.GetMetadata<PageActionDescriptor>() is { } page)
            {
                // Razor Pages checks every post itself, unless a page says otherwise.
                var compiled = page as CompiledPageActionDescriptor ?? await loader.LoadAsync(page, endpoint.Metadata);
                if (compiled.FilterDescriptors.Any(f => f.Filter is IgnoreAntiforgeryTokenAttribute))
                {
                    pagesThatIgnore.Add(endpoint.RoutePattern.RawText!.TrimStart('/'));
                }

                continue;
            }

            // No method named means every method, the unsafe ones too; the health check and the 404 change nothing.
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            var route = endpoint.RoutePattern.RawText!.TrimStart('/');
            if (methods is { Count: > 0 } ? methods.All(m => m is "GET" or "HEAD" or "OPTIONS") : route is "health" or "{**path}")
            {
                continue;
            }

            var policy = await AuthorizationPolicy.CombineAsync(
                provider, endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            var seesTheCookie = policy is not { AuthenticationSchemes.Count: > 0 }
                || policy.AuthenticationSchemes.Contains(AuthSchemes.Cookie)
                || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            if (!seesTheCookie)
            {
                continue;
            }

            (endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>()?.RequiresValidation == true ? checkedRoutes : missing).Add(route);
        }

        global::Xunit.Assert.True(missing.Count == 0, "No antiforgery check: " + string.Join(", ", missing));
        // A control: a walker that finds nothing would pass.
        global::Xunit.Assert.Contains("api/feedback", checkedRoutes);
        // The error page shows the answer to a post that was just refused, and has no handler that could change anything.
        global::Xunit.Assert.Equal(["error/{code:int?}"], pagesThatIgnore.Order(StringComparer.Ordinal));
    }

    private static string Key(RouteEndpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var method = methods is { Count: > 0 } ? string.Join(',', methods.Order(StringComparer.Ordinal)) : "*";
        return $"{method} {endpoint.RoutePattern.RawText!.TrimStart('/')}";
    }
}
