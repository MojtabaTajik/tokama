using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Tokama.Shared.Data.Entities;

/// <summary>
/// Owner: Saves. Other writers: Pruning deletes texts older than 30 days. One saved page: a bookmark.
/// </summary>
public sealed class Save
{
    public long Id { get; set; }

    /// <summary>http or https, at most 2,048 characters.</summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// The same canonical form as <c>items.canonical_url</c>; unique. An episode's is made from the sound's address, not
    /// from <see cref="Url"/>, so that one page can hold several.
    /// </summary>
    public string CanonicalUrl { get; set; } = "";

    /// <summary>Cleaned, at most 300 characters; the URL's host when the page has none.</summary>
    public string Title { get; set; } = "";

    public SaveKind Kind { get; set; }

    public short ReadMinutes { get; set; }

    /// <summary>The text arrived at or over the cap, so its end is missing: the server or the extension cut it.</summary>
    public bool Truncated { get; set; }

    public DateTimeOffset SavedAt { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }
}

public enum SaveKind
{
    Page,
    Video,

    /// <summary>A podcast episode: its text is a transcript, and its canonical address is that of the sound.</summary>
    Episode,
}

internal sealed class SaveConfiguration : IEntityTypeConfiguration<Save>
{
    public void Configure(EntityTypeBuilder<Save> builder)
    {
        builder.ToTable("saves");
        builder.HasIndex(x => x.CanonicalUrl).IsUnique();
        builder.HasIndex(x => x.SavedAt).IsDescending();
    }
}
