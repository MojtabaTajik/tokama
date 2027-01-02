using System.Globalization;
using System.Net;
using System.Text.Json;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.SafeHttp;

namespace Tokama.Features.Notifications.Push;

internal enum PushOutcome
{
    Sent,

    /// <summary>The push service no longer knows the subscription.</summary>
    Gone,

    /// <summary>The same message may pass later.</summary>
    Retry,

    /// <summary>The same message will not pass.</summary>
    Refused,
}

/// <param name="Error">A safe code; null when sent.</param>
internal readonly record struct PushResult(PushOutcome Outcome, string? Error = null, TimeSpan? RetryAfter = null);

/// <param name="Tag">A later notification with the same tag takes the place of this one. Also the <c>Topic</c> header.</param>
internal sealed record PushMessage(string Title, string Body, string Tag);

/// <summary>Sends one message to one device.</summary>
internal sealed class PushSender(PushKeys keys, VapidTokens tokens, SafeHttpClient http)
{
    public async Task<PushResult> SendAsync(PushDevice device, PushMessage message, TimeSpan timeToLive, CancellationToken ct)
    {
        var url = new Uri(device.Endpoint);
        var publicKey = await keys.PublicKeyAsync(ct);
        var authorization = await tokens.HeaderAsync(url.GetLeftPart(UriPartial.Authority), publicKey, keys.SigningKeyAsync, ct);

        // Signing replaces a key that can't be read, and every device stops with it: nothing to send.
        if (!(await keys.PublicKeyAsync(ct)).SequenceEqual(publicKey))
        {
            return new(PushOutcome.Gone, "key_replaced");
        }

        // Apple's declarative form: Safari shows it itself, and other browsers' service workers read the same members.
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            web_push = 8030,
            notification = new
            {
                title = message.Title,
                body = message.Body,
                navigate = device.SiteAddress + "/today",
                tag = message.Tag,
            },
        });
        var response = await http.PostAsync(
            url,
            WebPushCrypto.Encrypt(json, device.P256dh, device.Auth),
            [
                ("Authorization", authorization),
                ("Content-Encoding", "aes128gcm"),
                ("TTL", ((long)timeToLive.TotalSeconds).ToString(CultureInfo.InvariantCulture)),
                ("Topic", message.Tag),
            ],
            ct);
        return Read(response);
    }

    private static PushResult Read(SafeResponse response)
    {
        if (response.Error is { } error)
        {
            return error is SafeHttpError.Network or SafeHttpError.Timeout
                ? new(PushOutcome.Retry, "unreachable")
                : new(PushOutcome.Refused, "blocked");
        }

        var status = (int)response.StatusCode!.Value;
        var code = string.Create(CultureInfo.InvariantCulture, $"http_{status}");
        return response.StatusCode switch
        {
            _ when response.IsSuccess => new(PushOutcome.Sent),
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new(PushOutcome.Gone, code),
            HttpStatusCode.TooManyRequests => new(PushOutcome.Retry, code, response.RetryAfter),
            _ when status >= 500 => new(PushOutcome.Retry, code, response.RetryAfter),
            _ => new(PushOutcome.Refused, code),
        };
    }
}
