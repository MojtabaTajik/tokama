using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Saves;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Shared.Auth;

/// <summary>
/// What an anonymous caller gets from every endpoint that is not marked anonymous: 401 under <c>/api</c>, and a
/// redirect to <c>/signin</c> everywhere else. A caller with a working extension token is the same as an anonymous one
/// everywhere but on the extension's own addresses. <c>AnonymousEndpointTests</c> proves the metadata; this proves the
/// behaviour with the real schemes.
/// </summary>
public sealed partial class AnonymousBehaviourTests(TestDb db) : IClassFixture<TestDb>
{
    /// <summary>What the extension's token opens. Add one only on purpose.</summary>
    private static readonly string[] _extension = ["POST /api/saves", "POST /api/saves/episodes", "DELETE /api/saves/1", "POST /api/saves/connection", "DELETE /api/saves/connection"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_endpoint_that_is_not_anonymous_refuses_an_anonymous_caller_and_the_extension_token_opens_only_its_own(bool withToken)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie);
        using var client = factory.CreateSignInClient();
        using var anonymous = factory.CreateSignInClient();
        // A code of its own for each request: one of the walked addresses removes the code that calls it.
        async Task TakeFreshCodeAsync()
        {
            if (withToken)
            {
                await using var scope = factory.Services.CreateAsyncScope();
                await using var context = db.NewContext();
                await context.ExtensionTokens.ExecuteDeleteAsync(ct); // or five is the most
                var (code, _) = await scope.ServiceProvider.GetRequiredService<ExtensionTokens>().CreateAsync(TestAccount.Stamp, ct);
                // As after the extension connected with it: only then is it good for more than connecting.
                await context.ExtensionTokens
                    .ExecuteUpdateAsync(set => set.SetProperty(t => t.ConnectedAt, DateTimeOffset.UnixEpoch), ct);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", code);
            }
        }

        var loader = factory.Services.GetRequiredService<PageLoader>();

        var requests = new List<(string Method, string Path, bool Json)>();
        var endpoints = factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToList();
        foreach (var endpoint in endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is null))
        {
            var pattern = endpoint.RoutePattern.RawText!;
            if (pattern.Contains("{**", StringComparison.Ordinal))
            {
                continue;
            }

            var path = "/" + RouteValue().Replace(pattern.TrimStart('/'), "1");
            string[] methods;
            if (endpoint.Metadata.GetMetadata<PageActionDescriptor>() is { } page)
            {
                var compiled = page as CompiledPageActionDescriptor ?? await loader.LoadAsync(page, endpoint.Metadata);
                methods = [.. compiled.HandlerMethods.Select(h => h.HttpMethod!.ToUpperInvariant()).Append("GET").Distinct(StringComparer.Ordinal)];
            }
            else
            {
                methods = [.. endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"]];
            }

            // A JSON endpoint does not match a form post: that falls through to the anonymous 404 and proves nothing about it.
            var json = endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes.Contains("application/json") == true;
            requests.AddRange(methods.Select(m => (m, path, json)));
        }

        // A control: a walker that finds nothing would pass.
        Assert.Contains(("GET", "/settings/account", false), requests);
        Assert.Contains(("POST", "/signout", false), requests);
        Assert.All(_extension, address => Assert.Contains(requests, r => Address(r.Method, r.Path) == address));

        foreach (var (method, path, json) in requests)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method == "POST")
            {
                request.Content = json ? JsonContent.Create(new { }) : new FormUrlEncodedContent([]);
            }

            await TakeFreshCodeAsync();
            using var response = await client.SendAsync(request, ct);

            if (withToken && _extension.Contains(Address(method, path)))
            {
                // The control: the token works, so what the others answer is about the address.
                Assert.True(response.StatusCode != HttpStatusCode.Unauthorized, $"{method} {path} refused the extension's token.");
            }
            else if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path} answered {(int)response.StatusCode}.");
            }
            else
            {
                Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{method} {path} answered {(int)response.StatusCode}.");
                var location = response.Headers.Location!;
                var target = location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
                Assert.True(target.StartsWith("/signin", StringComparison.Ordinal), $"{method} {path} went to {target}.");
            }
        }

        // The open pages show a caller with the token what they show a stranger.
        foreach (var endpoint in endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null))
        {
            var path = "/" + RouteValue().Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), "1");
            await TakeFreshCodeAsync();
            using var theirs = await client.GetAsync(path, ct);
            using var strangers = await anonymous.GetAsync(path, ct);
            Assert.True(
                (theirs.StatusCode, theirs.Headers.Location?.OriginalString.Split('?')[0])
                    == (strangers.StatusCode, strangers.Headers.Location?.OriginalString.Split('?')[0]),
                $"GET {path} answers the extension's token in another way.");
        }
    }

    // A group's own route ends in a slash.
    private static string Address(string method, string path) => $"{method} {path.TrimEnd('/')}";

    [GeneratedRegex(@"\{[^}]+\}", RegexOptions.None, 1000)]
    private static partial Regex RouteValue();
}
