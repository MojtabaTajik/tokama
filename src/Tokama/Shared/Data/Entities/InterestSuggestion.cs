using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Interests. One request for changes to the saved list, from the quiz's articles and answers, with at most one
/// paid answer. Only checked changes are stored.
/// </summary>
public sealed class InterestSuggestion
{
    public long Id { get; set; }

    /// <summary>Not a foreign key: what a call cost stays when the quiz goes.</summary>
    public long QuizId { get; set; }

    /// <summary>The saved list that the changes are for.</summary>
    public string ListText { get; set; } = "";

    /// <summary>What the form held at the press, which can be an unsaved list. It comes back with the result.</summary>
    public string FormText { get; set; } = "";

    /// <summary>The saved version the form was drawn from, for the next save's conflict check.</summary>
    public long BaseId { get; set; }

    /// <summary>The quiz's articles as they were sent: what Tokama did and what the reader said.</summary>
    public List<SuggestArticle> Articles { get; set; } = [];

    public List<SuggestedChange> Changes { get; set; } = [];

    /// <summary>Never <see cref="TryStatus.Waiting"/>.</summary>
    public TryStatus Status { get; set; }

    /// <summary>An <c>AiErrorKinds</c> value, or <c>internal_error</c>.</summary>
    public string? ErrorKind { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? DueAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>
    /// Set just before the model is called, so that the request is never made a second time. It also dates the call for
    /// the limit and the month's cost.
    /// </summary>
    public DateTimeOffset? CalledAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>Set once <see cref="FormText"/> and a failure are not to be shown again. The changes stay.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    public string Provider { get; set; } = "";

    public string Model { get; set; } = "";

    public int InputTokens { get; set; }

    public int OutputTokens { get; set; }

    public int CacheReadTokens { get; set; }

    public int CacheWriteTokens { get; set; }

    public decimal CostUsd { get; set; }
}

/// <summary>A quiz article by its place in the quiz, with what Tokama did and what the reader said.</summary>
/// <param name="Topic">The topic it was picked under, when it has one.</param>
public sealed record SuggestArticle(int Position, bool Picked, bool Wanted, string? Topic);

public enum ChangeKind
{
    Raise,
    Lower,
    Describe,
    Add,
    Remove,
}

/// <summary>
/// One change to one topic. <see cref="Weight"/> and <see cref="Details"/> are the row as it was, both empty for an
/// added topic; the new ones are the row as it would be, both empty for a removed topic.
/// </summary>
public sealed record SuggestedChange
{
    public ChangeKind Kind { get; init; }

    public string Topic { get; init; } = "";

    /// <summary>The tab the topic is in, or is added to.</summary>
    public string Tab { get; init; } = "";

    public string Weight { get; init; } = "";

    public string Details { get; init; } = "";

    public string NewWeight { get; init; } = "";

    public string NewDetails { get; init; } = "";

    public string Reason { get; init; } = "";

    /// <summary>The places of the articles it comes from.</summary>
    public List<int> Articles { get; init; } = [];

    public bool Skipped { get; init; }
}

internal sealed class InterestSuggestionConfiguration : IEntityTypeConfiguration<InterestSuggestion>
{
    public void Configure(EntityTypeBuilder<InterestSuggestion> builder)
    {
        builder.ToTable("interest_suggestions");
        builder.Property(x => x.InputTokens).HasDefaultValue(0);
        builder.Property(x => x.OutputTokens).HasDefaultValue(0);
        builder.Property(x => x.CacheReadTokens).HasDefaultValue(0);
        builder.Property(x => x.CacheWriteTokens).HasDefaultValue(0);
        builder.Property(x => x.CostUsd).HasPrecision(12, 6).HasDefaultValue(0m);
        builder.HasIndex(x => x.DueAt).HasFilter("due_at IS NOT NULL");
        builder.ComplexCollection(x => x.Articles, a =>
        {
            a.ToJson();
            a.Property(x => x.Position).HasJsonPropertyName("position");
            a.Property(x => x.Picked).HasJsonPropertyName("picked");
            a.Property(x => x.Wanted).HasJsonPropertyName("wanted");
            a.Property(x => x.Topic).HasJsonPropertyName("topic");
        });
        builder.ComplexCollection(x => x.Changes, c =>
        {
            c.ToJson();
            c.Property(x => x.Kind).HasJsonPropertyName("kind").HasConversion(SnakeCaseEnumConverter.Create(typeof(ChangeKind)));
            c.Property(x => x.Topic).HasJsonPropertyName("topic");
            c.Property(x => x.Tab).HasJsonPropertyName("tab");
            c.Property(x => x.Weight).HasJsonPropertyName("weight");
            c.Property(x => x.Details).HasJsonPropertyName("details");
            c.Property(x => x.NewWeight).HasJsonPropertyName("new_weight");
            c.Property(x => x.NewDetails).HasJsonPropertyName("new_details");
            c.Property(x => x.Reason).HasJsonPropertyName("reason");
            c.PrimitiveCollection(x => x.Articles).HasJsonPropertyName("articles");
            c.Property(x => x.Skipped).HasJsonPropertyName("skipped");
        });
    }
}
