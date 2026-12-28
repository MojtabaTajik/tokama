using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Digests. A snapshot: <c>item_id</c> becomes null when the item is pruned. <c>tab</c> is at most 32
/// characters, enforced by Digests.
/// </summary>
public sealed class Pick
{
    public long Id { get; set; }

    public long DigestId { get; set; }

    public long? ItemId { get; set; }

    /// <summary>1-based order of the answer.</summary>
    public short Rank { get; set; }

    /// <summary>A key from the digest's <c>tabs</c> snapshot, or <c>other</c>.</summary>
    public string Tab { get; set; } = "";

    public string Rule { get; set; } = "";

    public PickWeight Weight { get; set; }

    public bool IsUrgent { get; set; }

    public bool IsUpdate { get; set; }

    public string? ExceptionalReason { get; set; }

    public string Summary { get; set; } = "";

    public string Why { get; set; } = "";

    public List<string> Evidence { get; set; } = [];

    public List<AlsoCoveredLink> AlsoCovered { get; set; } = [];

    public string Title { get; set; } = "";

    public string SourceTitle { get; set; } = "";

    public string? Url { get; set; }

    public string? Author { get; set; }

    public DateTimeOffset PublishedAt { get; set; }
}

public sealed record AlsoCoveredLink(string Source, string Title, string Url);

public enum PickWeight
{
    High,
    Med,
    Low,
    Exceptional,
}

internal sealed class PickConfiguration : IEntityTypeConfiguration<Pick>
{
    public void Configure(EntityTypeBuilder<Pick> builder)
    {
        builder.ToTable("picks");
        builder.HasOne<Digest>().WithMany().HasForeignKey(x => x.DigestId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Item>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(x => x.ItemId).IsUnique(); // an item is picked once; a pruned one leaves null, which never collides
        builder.HasIndex(x => new { x.DigestId, x.Rank }).IsUnique();
        builder.ComplexCollection(x => x.AlsoCovered, t =>
        {
            t.ToJson();
            t.Property(x => x.Source).HasJsonPropertyName("source");
            t.Property(x => x.Title).HasJsonPropertyName("title");
            t.Property(x => x.Url).HasJsonPropertyName("url");
        });
    }
}
