namespace Tokama.Shared.Scheduling;

/// <summary>
/// The first schedule: every day at one time. Setup calls it inside its transaction. An implementation
/// writes through the scoped <c>TokamaDbContext</c> and saves; it never commits. With no implementation (Schedules is
/// off), setup asks for no time.
/// </summary>
public interface IFirstSchedule
{
    /// <returns>False, with nothing written, when there is a schedule already.</returns>
    Task<bool> CreateAsync(string timeZone, TimeOnly time, CancellationToken ct);
}
