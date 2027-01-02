using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Versioning;
using Tokama.Tests.Infrastructure;

#pragma warning disable CA2100 // The SQL of these tests is written here.

namespace Tokama.Tests.Shared.Data;

/// <summary>The first change of the schema after the release: a database of 1.0.1 as 1.0.2 finds it.</summary>
public sealed class ReleasesMigrationTests : IDisposable
{
    private const string _keptColumns =
        "id, running_version, previous_version, check_enabled, answered_at, failed_at, latest_version";

    private readonly string _root = Directory.CreateTempSubdirectory("tokama-releases-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Live => Path.Combine(_root, "tokama.db");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Everything_stays_and_the_releases_are_asked_for_again()
    {
        DatabaseFile.NewFile(Live).Dispose();
        await using (var db = Open(DatabaseFile.ConnectionString(Live, pooling: false)))
        {
            await db.GetService<IMigrator>().MigrateAsync("Initial", Ct);
            var at = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
            foreach (var name in (string[])["one", "two", "three"])
            {
                db.Feeds.Add(new Feed { Url = $"https://{name}.example/feed", Title = name, NextFetchAt = at, CreatedAt = at });
            }

            db.Digests.Add(new Digest { Status = DigestStatus.Ok, Headline = "The day", StartedAt = at, Tabs = [new DigestTab("a", "A")] });
            await db.SaveChangesAsync(Ct);
            // Switched off, so that a migration that put the row's first values back would show.
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE updates SET running_version = '1.0.1', previous_version = '1.0.0', check_enabled = 0, asked_at = 1,
                    answered_at = 2, failed_at = 3, latest_version = '1.0.1', latest_published_at = 4, latest_notes = 'old notes'
                """,
                Ct);
        }

        var others = await DumpAsync(Live);
        var row = await RowsAsync(Live, $"SELECT {_keptColumns} FROM updates");

        var copy = await new DatabaseFile(_root, Open, AppVersion.Parse("1.0.2")!, TimeProvider.System, NullLogger<DatabaseFile>.Instance)
            .PrepareAsync(Ct);

        Assert.Equal(others, await DumpAsync(Live));
        // The start itself notes the new version; all else in the row is as it was.
        Assert.Equal(
            [row[0].Replace("|1.0.1|1.0.0|", "|1.0.2|1.0.1|", StringComparison.Ordinal)],
            await RowsAsync(Live, $"SELECT {_keptColumns} FROM updates"));
        Assert.Equal(["1|0"], await RowsAsync(Live, "SELECT asked_at IS NULL, more_releases FROM updates"));
        Assert.Equal(["0"], await RowsAsync(Live, "SELECT count(*) FROM releases"));
        Assert.Equal(["0"], await RowsAsync(Live, "SELECT count(*) FROM pragma_table_info('updates') WHERE name IN ('latest_notes', 'latest_published_at')"));
        await Assert.ThrowsAsync<SqliteException>(() => RowsAsync(Live, "INSERT INTO updates (id, check_enabled, more_releases) VALUES (2, 1, 0)"));

        // The copy from before has what the new file dropped.
        Assert.StartsWith("before-1.0.2-from-1.0.1-", copy, StringComparison.Ordinal);
        Assert.Equal(["old notes|1"], await RowsAsync(Path.Combine(_root, "backups", copy!), "SELECT latest_notes, asked_at FROM updates"));
    }

    private static TokamaDbContext Open(string connectionString) => new(TestDb.Options(connectionString));

    /// <summary>Every row of every table but the one that changes, the ones added since and EF's own.</summary>
    private static async Task<List<string>> DumpAsync(string file)
    {
        var tables = await RowsAsync(
            file,
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT IN ('updates', 'releases', 'pick_quizzes', 'pick_quiz_articles', 'interest_tries', 'interest_suggestions', 'push_key', 'push_devices') AND name NOT LIKE '\\_\\_EF%' ESCAPE '\\' ORDER BY name");
        var all = new List<string>();
        foreach (var table in tables)
        {
            all.Add(table);
            all.AddRange((await RowsAsync(file, $"SELECT * FROM \"{table}\"")).Order(StringComparer.Ordinal));
        }

        Assert.Contains(all, line => line.Contains("https://three.example/feed", StringComparison.Ordinal));
        Assert.Contains(all, line => line.Contains("The day", StringComparison.Ordinal));
        return all;
    }

    private static async Task<List<string>> RowsAsync(string file, string sql)
    {
        await using var connection = new SqliteConnection(DatabaseFile.ConnectionString(file, pooling: false));
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows;
    }
}
