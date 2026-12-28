using Microsoft.Extensions.Time.Testing;
using Tokama.Shared.Data;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Schedules;

/// <summary>A saved schedule is claimable by Digests, with the claim and the lease that Digests uses. Its own class, so its own database.</summary>
public sealed class ScheduleClaimTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly ClaimSpec _spec = new("schedules", "id", "next_due_at", "locked_until");

    [Fact]
    public async Task A_saved_schedule_is_claimed_once_when_it_is_due()
    {
        await using var s = await ScheduleSession.StartAsync(db);
        await s.SaveAsync("1234567", ["07:00"], "Europe/Amsterdam");   // next due 2026-12-22T06:00Z
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var claimer = new WorkClaimer(new TestContexts(db.ConnectionString), clock);
        var ct = TestContext.Current.CancellationToken;

        Assert.Empty(await claimer.ClaimAsync(_spec, 10, TimeSpan.FromMinutes(20), ct));

        clock.SetUtcNow(new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero));
        var claims = await claimer.ClaimAsync(_spec, 10, TimeSpan.FromMinutes(20), ct);

        Assert.Equal([1L], claims.Select(c => c.Id));
        Assert.Empty(await claimer.ClaimAsync(_spec, 10, TimeSpan.FromMinutes(20), ct));
    }
}
