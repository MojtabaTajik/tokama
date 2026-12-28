using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Digests.
/// </summary>
public sealed class Digest
{
    /// <summary>
    /// The most runs of one user that start in any 24 hours, scheduled and Run now together. Digests enforces it,
    /// and the digest page names it.
    /// </summary>
    public const int RunsPerDay = 6;

    public long Id { get; set; }

    public DigestStatus Status { get; set; }

    public DigestTrigger Trigger { get; set; }

    public string? ErrorKind { get; set; }

    public DateTimeOffset WindowStart { get; set; }

    public DateTimeOffset WindowEnd { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string? Provider { get; set; }

    public string? Model { get; set; }

    public string? Headline { get; set; }

    public int InputTokens { get; set; }

    public int OutputTokens { get; set; }

    public int CacheReadTokens { get; set; }

    public int CacheWriteTokens { get; set; }

    public decimal CostUsd { get; set; }

    /// <summary>After de-duplication, before the caps.</summary>
    public int ItemsInWindow { get; set; }

    /// <summary>Sent to the model.</summary>
    public int ItemsConsidered { get; set; }

    /// <summary><c>ItemsInWindow - ItemsConsidered</c>.</summary>
    public int ItemsDropped { get; set; }

    /// <summary>The excerpt length used for this digest.</summary>
    public int ExcerptChars { get; set; }

    /// <summary>A snapshot of the tabs at run time (jsonb).</summary>
    public List<DigestTab> Tabs { get; set; } = [];
}

public sealed record DigestTab(string Key, string Label);

public enum DigestStatus
{
    Running,
    Ok,
    Failed,
    Skipped,
}

public enum DigestTrigger
{
    Schedule,
    Manual,
}

internal sealed class DigestConfiguration : IEntityTypeConfiguration<Digest>
{
    public void Configure(EntityTypeBuilder<Digest> builder)
    {
        builder.ToTable("digests");
        builder.HasIndex(x => x.StartedAt);
        builder.Property(x => x.CostUsd).HasPrecision(12, 6);
        builder.ComplexCollection(x => x.Tabs, t =>
        {
            t.ToJson();
            t.Property(x => x.Key).HasJsonPropertyName("key");
            t.Property(x => x.Label).HasJsonPropertyName("label");
        });
    }
}
