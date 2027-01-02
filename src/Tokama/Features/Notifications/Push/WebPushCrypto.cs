using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tokama.Features.Notifications.Push;

/// <summary>Encrypts a push message for one browser (RFC 8291, one <c>aes128gcm</c> record of RFC 8188).</summary>
internal static class WebPushCrypto
{
    public const int PointBytes = 65;

    public const int AuthBytes = 16;

    private const int _saltBytes = 16;
    private const int _recordSize = 4096;
    private const int _tagBytes = 16;

    /// <summary>Whether the bytes are an uncompressed point on P-256.</summary>
    public static bool IsPoint(byte[] key)
    {
        if (key.Length != PointBytes || key[0] != 4)
        {
            return false;
        }

        try
        {
            using var imported = Import(key);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The body of the request to the push service, with a fresh sender key and salt.</summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] browserKey, byte[] auth)
    {
        using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(plaintext, browserKey, auth, sender, RandomNumberGenerator.GetBytes(_saltBytes));
    }

    internal static byte[] Encrypt(byte[] plaintext, byte[] browserKey, byte[] auth, ECDiffieHellman sender, byte[] salt)
    {
        var point = sender.ExportParameters(includePrivateParameters: false).Q;
        byte[] senderKey = [4, .. point.X!, .. point.Y!];

        using var receiver = Import(browserKey);
        var shared = sender.DeriveRawSecretAgreement(receiver.PublicKey);
        var input = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, auth, [.. "WebPush: info\0"u8, .. browserKey, .. senderKey]);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        byte[] record = [.. plaintext, 2]; // 2 marks the last record
        var header = _saltBytes + 4 + 1 + senderKey.Length;
        var body = new byte[header + record.Length + _tagBytes];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(_saltBytes), _recordSize);
        body[_saltBytes + 4] = (byte)senderKey.Length;
        senderKey.CopyTo(body, _saltBytes + 5);
        using var aes = new AesGcm(key, _tagBytes);
        aes.Encrypt(nonce, record, body.AsSpan(header, record.Length), body.AsSpan(header + record.Length));
        return body;
    }

    private static ECDiffieHellman Import(byte[] key) => ECDiffieHellman.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = key[1..33], Y = key[33..] },
    });
}
