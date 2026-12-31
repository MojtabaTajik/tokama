using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>Owner: Interests. The one "Check my picks" quiz that is kept: a new one replaces it.</summary>
public sealed class Quiz
{
    public long Id { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Owner: Interests. One article of the quiz. The page shows the item's text while the item is there; the copy kept here
/// is the fallback, because pruning may delete the item.
/// The answers live here only: they are no feedback, and the model never sees them.
/// </summary>
public sealed class QuizArticle
{
    public long QuizId { get; set; }

    /// <summary>1-based place in the shuffled list.</summary>
    public int Position { get; set; }

    /// <summary>Not a foreign key: the article stays when the item goes.</summary>
    public long ItemId { get; set; }

    public string Title { get; set; } = "";

    public string Source { get; set; } = "";

    public string? Url { get; set; }

    public DateTimeOffset PublishedAt { get; set; }

    public string Excerpt { get; set; } = "";

    /// <summary>What a try sends of the article: longer than <see cref="Excerpt"/>, and set once, at the first try.</summary>
    public string? TryText { get; set; }

    /// <summary>Set with <see cref="TryText"/>; null also when the article names none.</summary>
    public string? Author { get; set; }

    /// <summary>Whether a digest picked it, rather than leaving it out.</summary>
    public bool Picked { get; set; }

    /// <summary>The topic it was picked under; null when it was left out or matched no topic.</summary>
    public string? Topic { get; set; }

    /// <summary>When the digest that held it started.</summary>
    public DateTimeOffset DigestStartedAt { get; set; }

    /// <summary>"I'd read it"; null until answered.</summary>
    public bool? Answer { get; set; }
}

internal sealed class QuizConfiguration : IEntityTypeConfiguration<Quiz>
{
    public void Configure(EntityTypeBuilder<Quiz> builder) => builder.ToTable("pick_quizzes");
}

internal sealed class QuizArticleConfiguration : IEntityTypeConfiguration<QuizArticle>
{
    public void Configure(EntityTypeBuilder<QuizArticle> builder)
    {
        builder.ToTable("pick_quiz_articles");
        builder.HasKey(x => new { x.QuizId, x.Position });
        builder.Property(x => x.Position).ValueGeneratedNever();
        builder.HasOne<Quiz>().WithMany().HasForeignKey(x => x.QuizId).OnDelete(DeleteBehavior.Cascade);
    }
}
