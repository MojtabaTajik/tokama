using Microsoft.Extensions.Logging;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>Ids and fixed words only: never the interests, an article or an answer.</summary>
internal static partial class TryLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Try failed: run {RunId}: {ErrorKind}")]
    public static partial void TryFailed(this ILogger logger, long runId, string errorKind);

    [LoggerMessage(Level = LogLevel.Error, Message = "Try crashed: run {RunId}: {Failure}\n{Stack}")]
    public static partial void TryCrashed(this ILogger logger, long runId, string failure, string? stack);
}
