using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Saves. Other writers: Pruning deletes texts older than 30 days. The text of a save, apart from its row so
/// that it can be deleted alone. A save without a row here has no text. Characters are Unicode code points, here and
/// in <see cref="Segments"/>.
/// </summary>
public sealed class SaveText
{
    public long SaveId { get; set; }

    /// <summary>Cleaned, at most 100,000 characters, an episode's at most 150,000.</summary>
    public string Text { get; set; } = "";

    /// <summary>Video and episode: <c>[[offset, seconds], …]</c>, the offset in <see cref="Text"/> where each segment starts.</summary>
    public string? Segments { get; set; }
}

internal sealed class SaveTextConfiguration : IEntityTypeConfiguration<SaveText>
{
    public void Configure(EntityTypeBuilder<SaveText> builder)
    {
        builder.ToTable("save_texts");
        builder.HasKey(x => x.SaveId);
        builder.Property(x => x.SaveId).ValueGeneratedNever();
        builder.HasOne<Save>().WithOne().HasForeignKey<SaveText>(x => x.SaveId).OnDelete(DeleteBehavior.Cascade);
    }
}
