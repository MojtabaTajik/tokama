using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Updates;

/// <summary>For <c>ReviewHost</c>: a newer release is known, so the chip and Settings, About show it.</summary>
public static class UpdatesReviewData
{
    public static async Task InsertAsync(string connectionString)
    {
        await using var db = new TokamaDbContext(TestDb.Options(connectionString));
        var state = await db.UpdateStates.SingleAsync();
        state.LatestVersion = "1.5.0";
        db.Releases.Add(new Release
        {
            Version = "1.5.0",
            PublishedAt = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero),
            Notes = "Books can now be filled up in a thin week.\nFeeds on your own network, after you allow each address.\n"
                + "Fixed: a digest could start twice after a restart.",
        });
        state.AnsweredAt = new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.Zero); // the review host's fixed clock
        await db.SaveChangesAsync();
    }
}
