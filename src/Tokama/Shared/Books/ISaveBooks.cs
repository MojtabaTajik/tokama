namespace Tokama.Shared.Books;

/// <summary>Which book each save went into. Implemented by Books; not registered while that feature is off.</summary>
public interface ISaveBooks
{
    /// <summary>By the save's id. A save that no ready book used is not in it.</summary>
    Task<IReadOnlyDictionary<long, SaveBook>> FindAsync(long[] saveIds, CancellationToken ct);
}

/// <summary>What a save's card says of its book, and where that leads.</summary>
public sealed record SaveBook(string Text, string Href);
