using Microsoft.Extensions.Logging;

namespace Tokama.Features.Schedules;

internal static partial class SchedulesLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Schedule saved; next digest due {NextDueAt:O}")]
    public static partial void Saved(ILogger logger, DateTimeOffset nextDueAt);
}
