using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Notifications.Push;

/// <param name="Id">For the test and remove calls.</param>
/// <param name="Name">Like "Chrome on macOS".</param>
/// <param name="Stopped">It gets nothing until it is turned on again.</param>
/// <param name="EndpointHash">Lowercase hex SHA-256 of the endpoint's UTF-8 bytes: how the script finds "this device".</param>
public sealed record PushDeviceRow(long Id, string Name, bool Stopped, string EndpointHash);

/// <param name="PublicKey">Base64url without padding, for <c>applicationServerKey</c>.</param>
/// <param name="Devices">Oldest first.</param>
public sealed record PushPage(string PublicKey, IReadOnlyList<PushDeviceRow> Devices);

/// <summary>What a browser said about itself, checked.</summary>
internal sealed record PushSubscription(string Endpoint, byte[] P256dh, byte[] Auth, string Name, string SiteAddress);

/// <param name="TurnedOn">The device is new or was stopped: a test notification is due.</param>
internal readonly record struct PushSave(long Id, bool TurnedOn);

/// <summary>Writes <c>push_devices</c>, with <see cref="PushRunner"/> and <see cref="PushKeys"/>.</summary>
public sealed class PushDeviceStore(TokamaDbContext db, PushKeys keys, TimeProvider time)
{
    public const int MaxDevices = 10;

    /// <summary>What the notifications page shows of push.</summary>
    public async Task<PushPage> PageAsync(CancellationToken ct)
    {
        var publicKey = await keys.PublicKeyAsync(ct);
        var devices = await db.PushDevices.AsNoTracking().OrderBy(d => d.Id)
            .Select(d => new { d.Id, d.Name, d.EndedAt, d.Endpoint })
            .ToListAsync(ct);
        return new PushPage(
            Base64Url.EncodeToString(publicKey),
            [.. devices.Select(d => new PushDeviceRow(d.Id, d.Name, d.EndedAt is not null, Hash(d.Endpoint)))]);
    }

    /// <summary>
    /// Adds the device, or updates the row with the same endpoint; a stopped one is turned on again. Null when the
    /// device is new and there are already <see cref="MaxDevices"/>.
    /// </summary>
    internal async Task<PushSave?> SaveAsync(PushSubscription device, CancellationToken ct)
    {
        var now = time.GetUtcNow();

        // One statement: two devices at once cannot both take the last place.
        var added = await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO push_devices (endpoint, p256dh, auth, name, site_address, created_at, turned_on_at, attempts)
            SELECT {device.Endpoint}, {device.P256dh}, {device.Auth}, {device.Name}, {device.SiteAddress}, {now}, {now}, 0
            WHERE (SELECT count(*) FROM push_devices) < {MaxDevices}
            ON CONFLICT DO NOTHING
            """,
            ct);
        var row = await db.PushDevices.SingleOrDefaultAsync(d => d.Endpoint == device.Endpoint, ct);
        if (row is null)
        {
            return null;
        }

        var turnedOn = added > 0;
        if (!turnedOn)
        {
            row.P256dh = device.P256dh;
            row.Auth = device.Auth;
            row.Name = device.Name;
            row.SiteAddress = device.SiteAddress;
            if (row.EndedAt is not null)
            {
                turnedOn = true;
                row.EndedAt = null;
                row.TurnedOnAt = now;
                row.DigestId = null;
                row.Attempts = 0;
                row.NextAttemptAt = null;
                row.LastError = null;
            }

            await db.SaveChangesAsync(ct);
        }

        return new PushSave(row.Id, turnedOn);
    }

    internal Task<PushDevice?> FindAsync(long id, CancellationToken ct) =>
        db.PushDevices.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);

    /// <summary>The push service no longer knows it.</summary>
    internal Task StopAsync(PushDevice device, string? error, CancellationToken ct) =>
        db.PushDevices.Where(d => d.Id == device.Id && d.Endpoint == device.Endpoint && d.TurnedOnAt == device.TurnedOnAt)
            .ExecuteUpdateAsync(
                d => d.SetProperty(x => x.EndedAt, time.GetUtcNow())
                    .SetProperty(x => x.NextAttemptAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastError, error),
                ct);

    internal Task RemoveAsync(long id, CancellationToken ct) => db.PushDevices.Where(d => d.Id == id).ExecuteDeleteAsync(ct);

    private static string Hash(string endpoint) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
}
