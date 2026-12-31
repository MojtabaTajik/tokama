using Microsoft.Extensions.Logging;

namespace Tokama.Features.Books;

/// <summary>Ids only: never a title or a text of a book.</summary>
internal static partial class ShelfLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Book {BookId} can't be opened: what is stored of it is damaged.")]
    public static partial void Damaged(ILogger logger, long bookId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Book {BookId} names a cover photo that is not in the list, so its file has none.")]
    public static partial void CoverMissing(ILogger logger, long bookId);

    /// <summary>The types and where it was thrown. Never the exception itself: a message could hold the title.</summary>
    public static void CoverNotDrawn(ILogger logger, long bookId, Exception e) => CoverNotDrawn(
        logger, bookId, e.GetType().Name, e.InnerException?.GetType().Name ?? "none",
        string.Join(Environment.NewLine, e.InnerException?.StackTrace, e.StackTrace));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Book {BookId} has the plain photo as its cover: drawing on it failed with {Exception}, inner exception {Inner}.\n{Trace}")]
    private static partial void CoverNotDrawn(ILogger logger, long bookId, string exception, string inner, string trace);
}
