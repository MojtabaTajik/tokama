using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using Tokama.Shared.Text;
using Tokama.Shared.Versioning;

namespace Tokama.Shared.SafeHttp;

/// <summary>
/// GET for user-supplied URLs, and one POST for addresses that a browser hands over. GET has scheme, host and port rules on every hop, a connect-time address
/// guard, a hop limit, a total time limit and a body size limit. Failures come back as <see cref="SafeResponse.Error"/>.
/// </summary>
public sealed class SafeHttpClient
{
    public const int MaxRedirects = 5;

    /// <summary>The largest body of a POST.</summary>
    public const int MaxPostBytes = 4 * 1024;

    private static readonly TimeSpan _postTimeout = TimeSpan.FromSeconds(10);

    internal const string ClientName = "safe";
    internal const string HomeClientName = "safe-home";
    internal const string UserAgent = "Tokama/1.0 (+" + SourceRepo.Url + ")";

    private readonly IHttpClientFactory _factory;
    private readonly TimeProvider _time;
    private readonly bool _allowLoopback;

    internal SafeHttpClient(IHttpClientFactory factory, TimeProvider time, SafeHttpTestOptions test)
    {
        _factory = factory;
        _time = time;
        _allowLoopback = test.AllowLoopbackForTests;
    }

    public async Task<SafeResponse> GetAsync(Uri url, SafeRequestOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaxBodyBytes, 0);

        using var timeout = new CancellationTokenSource(options.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var current = url;
        var home = options.Home;
        var redirects = 0;
        Uri? permanent = null;
        var stillPermanent = true; // false after the first redirect that is not a 301 or 308
        try
        {
            using var client = _factory.CreateClient(ClientName);
            using var homeClient = home is null ? null : _factory.CreateClient(HomeClientName);
            while (true)
            {
                // Another host or port ends it for good: what that host says next is not the owner's word.
                if (home?.Matches(current) != true)
                {
                    home = null;
                }

                if (UrlRules.Check(current, _allowLoopback, home) is { } refused)
                {
                    return Fail(refused, current, redirects);
                }

                if (redirects > 0 && options.Follow?.Invoke(current) == false)
                {
                    return Fail(SafeHttpError.Blocked, current, redirects);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                request.Headers.Accept.ParseAdd(options.Accept ?? "*/*");
                if (options.IfNoneMatch is { } etag && EntityTagHeaderValue.TryParse(etag, out var tag))
                {
                    request.Headers.IfNoneMatch.Add(tag);
                }

                if (options.IfModifiedSince is { } since)
                {
                    request.Headers.IfModifiedSince = since;
                }

                if (home is not null)
                {
                    request.Options.Set(SafeConnector.HomeKey, home);
                }

                using var response = await (home is null ? client : homeClient!).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                    .ConfigureAwait(false);

                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    // NonValidated: the validating read parses the value as a Uri, and that throws for some texts.
                    if (!response.Headers.NonValidated.TryGetValues("Location", out var values) ||
                        values.FirstOrDefault() is not { } raw || string.IsNullOrWhiteSpace(raw) ||
                        !CanonicalUrl.TryCreate(current, raw, out var next))
                    {
                        return Fail(SafeHttpError.InvalidUrl, current, redirects);
                    }

                    if (next.IsAbsoluteUri && next.Fragment.Length > 0)
                    {
                        next = new Uri(next.GetLeftPart(UriPartial.Query));
                    }

                    if (++redirects > MaxRedirects)
                    {
                        return Fail(SafeHttpError.TooManyRedirects, next, redirects - 1);
                    }

                    if (stillPermanent && (int)response.StatusCode is 301 or 308)
                    {
                        permanent = next;
                    }
                    else
                    {
                        stillPermanent = false;
                    }

                    current = next;
                    continue; // the next pass re-checks UrlRules
                }

                // Never read a 304 body: it may carry the representation's Content-Length.
                var body = response.StatusCode == HttpStatusCode.NotModified
                    ? []
                    : await ReadBodyAsync(response, options.MaxBodyBytes, linked.Token).ConfigureAwait(false);
                return Success(response, current, body, redirects, permanent);
            }
        }
        catch (Exception e) when (IsTransport(e))
        {
            // Caller cancellation (worker shutdown) stays a cancellation.
            ct.ThrowIfCancellationRequested();
            return Fail(Classify(e), current, redirects);
        }
    }

    /// <summary>Whether <see cref="PostAsync"/> sends to the address: https, port 443, a public host by name or number.</summary>
    public static bool MayPostTo(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.Port == 443
            && UrlRules.Check(url, allowLoopback: false) is null;
    }

    /// <summary>
    /// One POST to a public https address, with no redirect and never to the own network. Only the status and
    /// <c>Retry-After</c> come back: the body of the answer is not read. A redirect is an answer like any other.
    /// </summary>
    public async Task<SafeResponse> PostAsync(
        Uri url, byte[] body, IReadOnlyList<(string Name, string Value)> headers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(body.Length, MaxPostBytes);
        if (!MayPostTo(url))
        {
            return Fail(SafeHttpError.Blocked, url, 0);
        }

        using var timeout = new CancellationTokenSource(_postTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var client = _factory.CreateClient(ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                Content = new ByteArrayContent(body),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            foreach (var (name, value) in headers)
            {
                if (!request.Headers.TryAddWithoutValidation(name, value))
                {
                    request.Content.Headers.TryAddWithoutValidation(name, value);
                }
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
            return Success(response, url, [], 0, permanent: null);
        }
        catch (Exception e) when (IsTransport(e))
        {
            ct.ThrowIfCancellationRequested();
            return Fail(Classify(e), url, 0);
        }
    }

    private static bool IsTransport(Exception e) =>
        e is OperationCanceledException or HttpRequestException or IOException or System.Net.Sockets.SocketException
            or AuthenticationException or SafeHttpBlockedException or SafeHttpTooLargeException or TimeoutException;

    private static SafeHttpError Classify(Exception e)
    {
        if (Chain(e).Any(x => x is SafeHttpBlockedException))
        {
            return SafeHttpError.Blocked;
        }

        if (Chain(e).Any(x => x is SafeHttpTooLargeException))
        {
            return SafeHttpError.TooLarge;
        }

        return Chain(e).Any(x => x is OperationCanceledException or TimeoutException)
            ? SafeHttpError.Timeout
            : SafeHttpError.Network;
    }

    private static IEnumerable<Exception> Chain(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            yield return x;
        }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max)
        {
            throw new SafeHttpTooLargeException();
        }

        using var buffer = new MemoryStream();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await ReadChunkAsync(stream, chunk, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > max)
            {
                throw new SafeHttpTooLargeException();
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // A corrupt gzip/deflate body throws InvalidDataException and a corrupt brotli body InvalidOperationException from
    // the decompression stream. Both mean "the server sent bad bytes": report them as a network failure. Only the read is
    // wrapped, so an InvalidOperationException from our own code still surfaces as the programming error it is.
    private static async Task<int> ReadChunkAsync(Stream stream, byte[] chunk, CancellationToken ct)
    {
        try
        {
            return await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
        {
            throw new IOException("The response body could not be decoded.", e);
        }
    }

    private static SafeResponse Fail(SafeHttpError error, Uri url, int redirects) =>
        new() { Error = error, FinalUrl = url, Redirects = redirects };

    private SafeResponse Success(HttpResponseMessage response, Uri url, byte[] body, int redirects, Uri? permanent)
    {
        TimeSpan? retryAfter = null;
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            retryAfter = delta;
        }
        else if (header?.Date is { } date)
        {
            var wait = date - _time.GetUtcNow();
            retryAfter = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return new SafeResponse
        {
            StatusCode = response.StatusCode,
            FinalUrl = url,
            Redirects = redirects,
            PermanentUrl = permanent,
            ETag = response.Headers.ETag?.ToString(),
            LastModified = response.Content.Headers.LastModified,
            ContentType = response.Content.Headers.ContentType?.ToString(),
            RetryAfter = retryAfter,
            CacheControl = response.Headers.CacheControl?.ToString(),
            Body = body,
        };
    }
}
