using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Tokama.Shared.Versioning;

namespace Tokama.Features.Notifications.Push;

/// <summary>
/// The <c>Authorization</c> value that says to a push service who sends (RFC 8292). One token per service is kept and
/// reused: Apple refuses a sender that makes more than one an hour. Registered once for the process.
/// </summary>
internal sealed class VapidTokens(TimeProvider time)
{
    private static readonly TimeSpan _valid = TimeSpan.FromHours(12);
    private static readonly TimeSpan _reused = TimeSpan.FromHours(11);
    private readonly ConcurrentDictionary<string, Token> _tokens = new(StringComparer.Ordinal);

    /// <param name="origin">The push service, as <c>https://host</c>.</param>
    /// <param name="publicKey">The key the device subscribed with.</param>
    /// <param name="signingKey">Asked only when a new token is needed: it reads a stored secret.</param>
    public async Task<string> HeaderAsync(
        string origin, byte[] publicKey, Func<CancellationToken, Task<ECParameters>> signingKey, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var key = Base64Url.EncodeToString(publicKey);
        if (_tokens.TryGetValue(origin, out var kept) && kept.Key == key && now < kept.MadeAt + _reused)
        {
            return kept.Header;
        }

        using var signer = ECDsa.Create(await signingKey(ct));
        var unsigned = Part(new { typ = "JWT", alg = "ES256" }) + "."
            + Part(new { aud = origin, exp = (now + _valid).ToUnixTimeSeconds(), sub = SourceRepo.Url });
        // .NET writes r and s side by side, which is what JWS asks for (not DER).
        var signature = signer.SignData(System.Text.Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256);
        var header = $"vapid t={unsigned}.{Base64Url.EncodeToString(signature)}, k={key}";
        _tokens[origin] = new Token(header, key, now);
        return header;
    }

    private static string Part<T>(T value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));

    private sealed record Token(string Header, string Key, DateTimeOffset MadeAt);
}
