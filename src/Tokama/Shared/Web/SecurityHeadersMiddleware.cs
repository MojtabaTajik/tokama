using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Tokama.Shared.Web;

/// <summary>Adds the security headers to every response, and <c>Cache-Control: no-store</c> unless the handler set its own. No HSTS: that is for the proxy that ends TLS, and the app also answers over plain http.</summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    private const string _contentSecurityPolicy =
        "default-src 'none'; img-src 'self' data:; style-src 'self'; script-src 'self'; font-src 'self'; " +
        "connect-src 'self'; manifest-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    // For an endpoint marked with SandboxedResponse.
    private const string _sandboxPolicy = "default-src 'none'; sandbox";

    public Task InvokeAsync(HttpContext context)
    {
        // All of it in OnStarting: a response that was cleared after an error still gets the headers.
        // Default-deny for caches: a handler that wants caching sets Cache-Control itself, so that no page of one reader is cached.
        // Not a value set up front: antiforgery and the exception handler write their own no-store values, and
        // antiforgery logs a warning when it has to replace an existing one.
        context.Response.OnStarting(
            static state =>
            {
                var response = (HttpResponse)state;
                var headers = response.Headers;
                headers.ContentSecurityPolicy = response.HttpContext.GetEndpoint()?.Metadata.GetMetadata<SandboxedResponse>() is null
                    ? _contentSecurityPolicy
                    : _sandboxPolicy;
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
                // An error page is re-executed after a handler that may have set a public Cache-Control (the first
                // handler's headers survive the re-execute). The page holds per-user content, so it is never cached.
                var errorPage = response.HttpContext.Features.Get<IStatusCodeReExecuteFeature>() is not null;
                if (errorPage || StringValues.IsNullOrEmpty(headers.CacheControl))
                {
                    headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            },
            context.Response);

        return next(context);
    }
}
