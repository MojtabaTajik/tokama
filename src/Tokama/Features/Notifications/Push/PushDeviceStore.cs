using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;

namespace Tokama.Features.Notifications.Push;

/// <param name="Id">For the test and remove calls.</param>
/// <param name="Name">Like "Chrome on macOS".</param>
/// <param name="Stopped">It gets nothing until it is turned on again.</param>
/// <param name="EndpointHash">Lowercase hex SHA-256 of the endpoint's UTF-8 bytes: how the script finds "this device".</param>
public sealed record PushDeviceRow(long Id, string Name, bool Stopped, string EndpointHash);

/// <param name="PublicKey">Base64url without padding, for <c>applicationServerKey</c>.</param>
/// <param name="Devices">Oldest first.</param>
public sealed record PushPage(string PublicKey, IReadOnlyList<PushDeviceRow> Devices);

/// <summary>Writes <c>push_devices</c>.</summary>
public sealed class PushDeviceStore(TokamaDbContext db, PushKeys keys)
{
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

    private static string Hash(string endpoint) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
}
