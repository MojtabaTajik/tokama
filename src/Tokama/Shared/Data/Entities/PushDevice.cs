using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Notifications. A browser that gets a push when a digest is ready. The row is also its queue: it holds the one
/// digest that waits or was sent last, so a newer digest takes the place of an older one.
/// </summary>
public sealed class PushDevice
{
    public long Id { get; set; }

    /// <summary>The address of the push service for this browser, as the browser gave it. Never shown or logged.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>The browser's public key, 65 bytes.</summary>
    public byte[] P256dh { get; set; } = [];

    /// <summary>The browser's 16-byte secret.</summary>
    public byte[] Auth { get; set; } = [];

    public string Name { get; set; } = "";

    /// <summary>The address the owner opened Tokama at when the device was turned on. The push links to it.</summary>
    public string SiteAddress { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it was turned on last. Pushes are only about what finished after this.</summary>
    public DateTimeOffset TurnedOnAt { get; set; }

    public long? DigestId { get; set; }

    public int Attempts { get; set; }

    /// <summary>Null: nothing waits.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    public DateTimeOffset? LastSentAt { get; set; }

    /// <summary>A safe code, never the push service's words.</summary>
    public string? LastError { get; set; }

    /// <summary>Set when the device has stopped: it gets nothing until it is turned on again.</summary>
    public DateTimeOffset? EndedAt { get; set; }
}

internal sealed class PushDeviceConfiguration : IEntityTypeConfiguration<PushDevice>
{
    public void Configure(EntityTypeBuilder<PushDevice> builder)
    {
        builder.ToTable("push_devices");
        builder.HasKey(x => x.Id);
        builder.HasIndex(x => x.Endpoint).IsUnique();
        builder.HasOne<Digest>().WithMany().HasForeignKey(x => x.DigestId).OnDelete(DeleteBehavior.SetNull);
    }
}
