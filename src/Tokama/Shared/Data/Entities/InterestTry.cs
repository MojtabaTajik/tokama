using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Interests. One ranking of the quiz's articles against a list that may not be saved, with at most one paid
/// answer. The run of a changed list points to the run of the saved one, its baseline. Scores are not stored: they
/// follow the reader's answers.
/// </summary>
public sealed class InterestTry
{
    public long Id { get; set; }

    /// <summary>Not a foreign key: what a run cost stays when the quiz goes.</summary>
    public long QuizId { get; set; }

    /// <summary>The interests of this run.</summary>
    public string Text { get; set; } = "";

    /// <summary>The saved version the form was drawn from, for the next save's conflict check.</summary>
    public long BaseId { get; set; }

    /// <summary>Null on a baseline.</summary>
    public long? BaselineId { get; set; }

    public TryStatus Status { get; set; }

    /// <summary>An <c>AiErrorKinds</c> value, or <c>internal_error</c>.</summary>
    public string? ErrorKind { get; set; }

    public List<TryPick> Picks { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? DueAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>
    /// Set just before the model is called, so that the run is never made a second time. It also dates the run for the
    /// limit and the month's cost.
    /// </summary>
    public DateTimeOffset? CalledAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>Set once the reader is done with the try.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    public string Provider { get; set; } = "";

    public string Model { get; set; } = "";

    public int InputTokens { get; set; }

    public int OutputTokens { get; set; }

    public int CacheReadTokens { get; set; }

    public int CacheWriteTokens { get; set; }

    public decimal CostUsd { get; set; }
}

/// <summary>A quiz article that a run picked, by its place in the quiz.</summary>
public sealed record TryPick(int Position, string? Topic);

public enum TryStatus
{
    /// <summary>Until its baseline is done.</summary>
    Waiting,
    Queued,
    Ok,
    Failed,
}

internal sealed class InterestTryConfiguration : IEntityTypeConfiguration<InterestTry>
{
    public void Configure(EntityTypeBuilder<InterestTry> builder)
    {
        builder.ToTable("interest_tries");
        builder.Property(x => x.InputTokens).HasDefaultValue(0);
        builder.Property(x => x.OutputTokens).HasDefaultValue(0);
        builder.Property(x => x.CacheReadTokens).HasDefaultValue(0);
        builder.Property(x => x.CacheWriteTokens).HasDefaultValue(0);
        builder.Property(x => x.CostUsd).HasPrecision(12, 6).HasDefaultValue(0m);
        builder.HasIndex(x => x.DueAt).HasFilter("due_at IS NOT NULL");
        builder.ComplexCollection(x => x.Picks, p =>
        {
            p.ToJson();
            p.Property(x => x.Position).HasJsonPropertyName("position");
            p.Property(x => x.Topic).HasJsonPropertyName("topic");
        });
    }
}
