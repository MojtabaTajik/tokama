using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Secrets;

namespace Tokama.Features.Notifications.Push;

/// <summary>Writes <c>push_key</c>. The public half is stored in clear, so a page that shows it reads no secret.</summary>
public sealed class PushKeys(TokamaDbContext db, ISecretProtector secrets, TimeProvider time)
{
    /// <summary>The key that a browser subscribes with. Made on first use.</summary>
    internal async Task<byte[]> PublicKeyAsync(CancellationToken ct)
    {
        if (await db.PushKeys.Select(k => k.PublicKey).SingleOrDefaultAsync(ct) is { } stored)
        {
            return stored;
        }

        await MakeAsync(ct);
        return await db.PushKeys.Select(k => k.PublicKey).SingleAsync(ct);
    }

    /// <summary>
    /// The pair to sign with. A stored pair that can't be read is replaced, and every device stops: each subscription is
    /// tied to the old public key.
    /// </summary>
    internal async Task<ECParameters> SigningKeyAsync(CancellationToken ct)
    {
        await PublicKeyAsync(ct);
        var stored = await db.PushKeys.AsNoTracking().SingleAsync(ct);
        try
        {
            return new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = stored.PublicKey[1..33], Y = stored.PublicKey[33..] },
                D = Base64Url.DecodeFromChars(secrets.Unprotect(SecretNames.PushKey, stored.PrivateKey)),
            };
        }
        catch (SecretUnreadableException)
        {
            var now = time.GetUtcNow();
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                // Only the row that failed: another caller may have replaced it already.
                if (await db.PushKeys.Where(k => k.PrivateKey == stored.PrivateKey).ExecuteDeleteAsync(ct) > 0)
                {
                    await db.PushDevices.Where(d => d.EndedAt == null).ExecuteUpdateAsync(
                        d => d.SetProperty(x => x.EndedAt, now).SetProperty(x => x.NextAttemptAt, (DateTimeOffset?)null), ct);
                }

                await transaction.CommitAsync(ct);
            }

            return await SigningKeyAsync(ct);
        }
    }

    private async Task MakeAsync(CancellationToken ct)
    {
        using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = pair.ExportParameters(includePrivateParameters: true);
        byte[] publicKey = [4, .. parameters.Q.X!, .. parameters.Q.Y!];
        var privateKey = secrets.Protect(SecretNames.PushKey, Base64Url.EncodeToString(parameters.D));

        // Two first pages at once: the first row wins, and both read it.
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO push_key (id, public_key, private_key, created_at)
            VALUES (1, {publicKey}, {privateKey}, {time.GetUtcNow()})
            ON CONFLICT DO NOTHING
            """,
            ct);
    }
}
