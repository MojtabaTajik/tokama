using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.SafeHttp;

namespace Tokama.Tests.Features.Notifications;

/// <summary>A browser's half of a subscription: it can read what was encrypted for it.</summary>
internal sealed class FakeBrowser : IDisposable
{
    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public FakeBrowser(string id = "one")
    {
        Endpoint = $"https://push.example.net/send/{id}";
        var point = _key.ExportParameters(false).Q;
        P256dh = [4, .. point.X!, .. point.Y!];
    }

    public string Endpoint { get; }

    public byte[] P256dh { get; }

    public byte[] Auth { get; } = RandomNumberGenerator.GetBytes(16);

    /// <summary>The other side of RFC 8291, written apart from the app's code.</summary>
    public JsonElement Read(byte[] body)
    {
        var salt = body[..16];
        Assert.Equal(4096u, BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)));
        var senderKey = body[21..(21 + body[20])];
        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = senderKey[1..33], Y = senderKey[33..] },
        });
        var shared = _key.DeriveRawSecretAgreement(sender.PublicKey);
        var input = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, Auth, [.. "WebPush: info\0"u8, .. P256dh, .. senderKey]);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
        var cipher = body[(21 + senderKey.Length)..];
        var plain = new byte[cipher.Length - 16];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher.AsSpan(0, plain.Length), cipher.AsSpan(plain.Length), plain);
        Assert.Equal(2, plain[^1]);
        return JsonSerializer.Deserialize<JsonElement>(plain.AsSpan(0, plain.Length - 1));
    }

    public void Dispose() => _key.Dispose();
}

internal sealed record Pushed(string Url, Dictionary<string, string> Headers, byte[] Body);

/// <summary>The stand-in for every push service. No request leaves the process.</summary>
internal sealed class FakePushService : HttpMessageHandler
{
    private readonly List<Pushed> _requests = [];

    public IReadOnlyList<Pushed> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>The answer to a request; 201 unless a test says other.</summary>
    public Func<Pushed, Task<HttpResponseMessage>> Answer { get; set; } = _ => Status(HttpStatusCode.Created);

    public static Task<HttpResponseMessage> Status(HttpStatusCode status) => Task.FromResult(new HttpResponseMessage(status));

    public void Register(IServiceCollection services) =>
        services.AddHttpClient(SafeHttpClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        var headers = request.Headers.Concat(request.Content!.Headers)
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var pushed = new Pushed(request.RequestUri!.AbsoluteUri, headers, await request.Content.ReadAsByteArrayAsync(cancellationToken));
        lock (_requests)
        {
            _requests.Add(pushed);
        }

        return await Answer(pushed);
    }

    protected override void Dispose(bool disposing)
    {
        // The factory owns handlers; a test reads the requests after the host is gone.
        base.Dispose(disposing);
    }

    /// <summary>Checks the <c>vapid</c> token as a push service does, and returns its claims.</summary>
    public static JsonElement Claims(Pushed pushed, string publicKey)
    {
        var header = pushed.Headers["Authorization"];
        Assert.StartsWith("vapid t=", header, StringComparison.Ordinal);
        var parts = header["vapid t=".Length..].Split(", k=");
        Assert.Equal(publicKey, parts[1]);
        var key = Base64Url.DecodeFromChars(parts[1]);
        var token = parts[0].Split('.');
        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key[1..33], Y = key[33..] },
        });
        var signature = Base64Url.DecodeFromChars(token[2]);
        Assert.Equal(64, signature.Length);
        Assert.True(verifier.VerifyData(Encoding.ASCII.GetBytes(token[0] + "." + token[1]), signature, HashAlgorithmName.SHA256));
        Assert.Equal("ES256", JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(token[0])).GetProperty("alg").GetString());
        return JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(token[1]));
    }
}
