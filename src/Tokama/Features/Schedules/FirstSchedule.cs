using Tokama.Shared.Scheduling;

namespace Tokama.Features.Schedules;

internal sealed class FirstSchedule(ScheduleStore store) : IFirstSchedule
{
    private static readonly int[] _everyDay = [1, 2, 3, 4, 5, 6, 7];

    public Task<bool> CreateAsync(string timeZone, TimeOnly time, CancellationToken ct) =>
        store.CreateAsync(new ScheduleValues(timeZone, _everyDay, [time]), ct);
}
