using Microsoft.Extensions.Options;
using Tokama.Features.Digests.Run;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Digests;

/// <summary>The settings of digests that the app refuses to start with.</summary>
public sealed class DigestsHostTests(PostgresFixture postgres) : DigestTestBase(postgres)
{
    [Fact]
    public void A_live_run_cannot_lose_its_lease()
    {
        Assert.True(Schedule.RunLease > DigestRunner.Budget);
        Assert.True(DigestRunner.Budget >= AiProviderOptions.MaxTimeout);
    }

    [Theory]
    [InlineData("Digests:Caps:ExcerptMinChars", "2000", "Digests:Caps:ExcerptMinChars")]
    [InlineData("Ai:Providers:anthropic:Timeout", "00:07:59", "Ai:Providers:anthropic:Timeout")]
    [InlineData("Ai:Providers:anthropic:Timeout", "00:10:01", "Ai:Providers:anthropic:Timeout")]
    public async Task A_setting_that_no_digest_could_run_with_stops_the_start(string setting, string value, string named)
    {
        using var host = TestHosts.BuildDigest(Db.ConnectionString, new Dictionary<string, string?> { [setting] = value });

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        Assert.Contains(named, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("00:08:00")]
    [InlineData("00:10:00")]
    public async Task The_allowed_provider_timeouts_start(string timeout)
    {
        using var host = TestHosts.BuildDigest(
            Db.ConnectionString, new Dictionary<string, string?> { ["Ai:Providers:anthropic:Timeout"] = timeout });

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }
}
