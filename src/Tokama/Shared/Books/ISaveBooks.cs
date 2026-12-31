namespace Tokama.Shared.Books;

/// <summary>What the books know of the saves. Implemented by Books; not registered while that feature is off.</summary>
public interface ISaveBooks
{
    /// <summary>By the save's id. A save that no ready book used is not in it.</summary>
    Task<IReadOnlyDictionary<long, SaveBook>> FindAsync(long[] saveIds, CancellationToken ct);

    /// <summary>What to ask before this save is archived; null when archiving it takes it out of no book.</summary>
    Task<string?> ArchiveQuestionAsync(long saveId, CancellationToken ct);
}

/// <summary>What a save's card says of its book, and where that leads.</summary>
public sealed record SaveBook(string Text, string Href);
