using Microsoft.Extensions.Logging;

namespace Tokama.Features.Books;

/// <summary>Ids only: never a title or a text of a book.</summary>
internal static partial class ShelfLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Book {BookId} can't be opened: what is stored of it is damaged.")]
    public static partial void Damaged(ILogger logger, long bookId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Book {BookId} names a cover photo that is not in the list, so its file has none.")]
    public static partial void CoverMissing(ILogger logger, long bookId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Book {BookId} has the plain photo as its cover: drawing on it failed with {Exception}.")]
    public static partial void CoverNotDrawn(ILogger logger, long bookId, string exception);
}
