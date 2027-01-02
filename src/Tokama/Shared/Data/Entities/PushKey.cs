using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Notifications. The key pair that says to a push service who sends (RFC 8292). One row or none, id 1: it is
/// made when first needed. Every browser subscription is tied to <see cref="PublicKey"/>.
/// </summary>
public sealed class PushKey
{
    public short Id { get; set; } = 1;

    /// <summary>The uncompressed P-256 point, 65 bytes.</summary>
    public byte[] PublicKey { get; set; } = [];

    /// <summary>Protected under <c>SecretNames.PushKey</c>.</summary>
    public byte[] PrivateKey { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class PushKeyConfiguration : IEntityTypeConfiguration<PushKey>
{
    public void Configure(EntityTypeBuilder<PushKey> builder)
    {
        builder.ToTable("push_key", table => table.HasCheckConstraint("ck_push_key_one_row", "id = 1"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
    }
}
