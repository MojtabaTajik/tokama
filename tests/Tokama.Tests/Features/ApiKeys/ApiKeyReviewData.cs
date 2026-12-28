using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Secrets;
using Tokama.Tests.Infrastructure;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.ApiKeys;

/// <summary>
/// Sample rows for the visual review of <c>/settings/api-key</c> (see <see cref="ReviewHost"/>). The state comes from
/// the environment variable <c>TOKAMA_REVIEW_API_KEY_STATE</c>: <c>none</c> (default), <c>working</c> (valid, checked
/// just now, no digest yet), <c>used</c> (valid, with a digest that finished today and one of last month, both with
/// a cost), <c>refused</c> (the provider
/// refused it) or <c>unreadable</c> (Tokama cannot decrypt its copy). The review host's clock stands at
/// 2026-12-21 12:00 UTC, which is 13:00 in Amsterdam. The key ends in <c>4f2a</c>, as on the board. It is a made-up
/// string and the envelope is encrypted with a throwaway pair. Every state but <c>none</c> also gives the owner a daily
/// schedule, so it changes what <c>/settings/schedule</c> shows.
/// </summary>
internal static class ApiKeyReviewData
{
    private const string _key = "sk-ant-api03-REVIEWREVIEWREVIEWREVIEWREVIEW-4f2a";

    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    public static async Task InsertAsync(string connectionString)
    {
        var state = Environment.GetEnvironmentVariable("TOKAMA_REVIEW_API_KEY_STATE") ?? "none";
        await using var db = new TokamaDbContext(
            new DbContextOptionsBuilder<TokamaDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().Options);

        if (state != "none")
        {
            if (!await db.Schedules.AnyAsync()) // InterestsReviewData may have added it
            {
                db.Schedules.Add(new Schedule
                {
                    TimeZone = "Europe/Amsterdam",
                    Days = [1, 2, 3, 4, 5, 6, 7],
                    Times = [new TimeOnly(7, 0)],
                    NextDueAt = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero),
                    UpdatedAt = _now,
                });
            }

            var stored = TestSecrets.For(db.Database.GetConnectionString()!).Protect(SecretNames.ApiKey, _key);
            var invalid = state is "refused" or "unreadable";
            var checkedAt = state == "working" ? _now : _now.AddDays(-1);
            db.ApiKeys.Add(new ApiKey
            {
                Provider = "anthropic",
                Model = "claude-sonnet-5-6",
                Ciphertext = stored,
                Last4 = "4f2a",
                Status = invalid ? ApiKeyStatus.Invalid : ApiKeyStatus.Valid,
                InvalidReason = state switch
                {
                    "refused" => ApiKeyInvalidReason.Refused,
                    "unreadable" => ApiKeyInvalidReason.Unreadable,
                    _ => null,
                },
                CheckedAt = checkedAt,
                UpdatedAt = invalid ? new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero) : checkedAt,
            });
        }

        if (state == "used")
        {
            var startedAt = new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
            db.Digests.Add(new DigestRow
            {
                Status = DigestStatus.Ok,
                Trigger = DigestTrigger.Schedule,
                WindowStart = startedAt.AddHours(-24),
                WindowEnd = startedAt,
                StartedAt = startedAt,
                FinishedAt = startedAt.AddMinutes(2),
                CostUsd = 4.12m,
            });
            var lastMonth = startedAt.AddMonths(-1);
            db.Digests.Add(new DigestRow
            {
                Status = DigestStatus.Ok,
                Trigger = DigestTrigger.Schedule,
                WindowStart = lastMonth.AddHours(-24),
                WindowEnd = lastMonth,
                StartedAt = lastMonth,
                FinishedAt = lastMonth.AddMinutes(2),
                CostUsd = 9.80m,
            });
        }

        await db.SaveChangesAsync();
    }
}
