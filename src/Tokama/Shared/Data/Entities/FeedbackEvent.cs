using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Feedback. Append-only. A read can be taken back by a later <c>MarkUnread</c>: <c>pick_states</c> holds what is
/// true now.
/// </summary>
public sealed class FeedbackEvent
{
    public long Id { get; set; }

    public long DigestId { get; set; }

    public long? PickId { get; set; }

    /// <summary>No foreign key: the event outlives the item.</summary>
    public long? ItemId { get; set; }

    public FeedbackAction Action { get; set; }

    public RatingReason? Reason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public enum FeedbackAction
{
    Click,
    WorthIt,
    NotInterested,
    MarkRead,
    MarkUnread,
    Undo,
    ShouldHavePicked,
    UndoShouldHavePicked,
}

internal sealed class FeedbackEventConfiguration : IEntityTypeConfiguration<FeedbackEvent>
{
    public void Configure(EntityTypeBuilder<FeedbackEvent> builder)
    {
        builder.ToTable("feedback_events");
        builder.HasOne<Digest>().WithMany().HasForeignKey(x => x.DigestId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Pick>().WithMany().HasForeignKey(x => x.PickId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => x.CreatedAt);
    }
}
