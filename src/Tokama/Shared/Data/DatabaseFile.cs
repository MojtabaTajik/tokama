using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Shared.Versioning;

namespace Tokama.Shared.Data;

/// <summary>What the database file is to this version of Tokama.</summary>
public enum DatabaseState
{
    Missing,
    Pending,

    /// <summary>It has a migration that this version does not know: a newer Tokama changed it.</summary>
    Unknown,
    Current,
}

/// <summary>
/// Makes the database file ready before anything reads it. A change of the schema never touches the live file: it runs
/// on a copy beside it, which then takes its place in one step. So whatever fails, the live file is as it was.
/// </summary>
/// <param name="root">The data folder.</param>
/// <param name="open">
/// A context for a connection string. Build it from plain options, without the app's logger: what EF Core logs about a
/// failed command or migration holds SQL and paths.
/// </param>
/// <param name="version">The version that is starting.</param>
/// <param name="time">Stamps the name of a copy.</param>
/// <param name="logger">Gets the class of a failure, its SQLite code and the migration, never its message.</param>
/// <param name="freeSpace">The free bytes on the disk of a folder. Null asks the system.</param>
public sealed partial class DatabaseFile(
    string root,
    Func<string, DbContext> open,
    AppVersion version,
    TimeProvider time,
    ILogger<DatabaseFile> logger,
    Func<string, long>? freeSpace = null)
{
    private const long _spare = 64L * 1024 * 1024;

    private const string _goBack =
        "Nothing was changed. To go back, set the image line in compose.yaml back to the version you had before, then run  docker compose up -d";

    private const string _restore =
        "To put a copy back, run  docker compose stop  and then  docker compose run --rm tokama restore  "
        + "in the folder that holds compose.yaml. The second command lists your copies.";

    private const string _inUse =
        "tokama.db is in use by another program. Close that program and start Tokama again.";

    internal const string CannotUseFiles = "Tokama can't use the files of its database. Check the data folder and the owner of its files.";

    private const UnixFileMode _ownerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private string _migration = "none";

    private enum Step
    {
        Read,
        Create,
        Update,
    }

    public string Root { get; } = root;

    public string Live { get; } = Path.Combine(root, "tokama.db");

    private string Next => Live + ".new";

    private string Backups => Path.Combine(Root, "backups");

    /// <summary>A connection to a database that is there: it never makes one.</summary>
    public static string ConnectionString(string path, bool pooling = true) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadWrite,
        ForeignKeys = true,
        DefaultTimeout = 30,
        Pooling = pooling,
    }.ToString();

    /// <summary>
    /// What the file is, and nothing else: no clean-up, no new file and no change, so it is safe beside a running app.
    /// </summary>
    public async Task<DatabaseState> StateAsync(CancellationToken ct)
    {
        if (!File.Exists(Live))
        {
            return DatabaseState.Missing;
        }

        try
        {
            OpenForWriting();
            await using var db = open(ConnectionString(Live, pooling: false));
            return await StateOfAsync(db, ct);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            LogFailed(logger, e.GetType().Name, SqliteCode(e), "none");
            throw new DatabaseStartException(Text(Step.Read, e));
        }
    }

    /// <summary>
    /// Creates the database, or brings it up to this version. The caller holds the <see cref="DataFolderLock"/>.
    /// </summary>
    /// <returns>The name of the copy that was made, or null when the schema was current or the file is new.</returns>
    /// <exception cref="DatabaseStartException">The app must not start.</exception>
    public async Task<string?> PrepareAsync(CancellationToken ct)
    {
        var step = Step.Read;
        _migration = "none";
        try
        {
            RemoveLeftovers();
            if (!File.Exists(Live))
            {
                // SQLite would write either into a new database of that name. Something went wrong outside Tokama, so
                // nothing is removed here: a person decides.
                foreach (var end in (string[])["-wal", "-journal"])
                {
                    if (File.Exists(Live + end))
                    {
                        throw new DatabaseStartException($"tokama.db is missing but tokama.db{end} is there. {_restore}");
                    }
                }

                step = Step.Create;
                await CreateAsync(ct);
                await MigrateAsync(ct);
                File.Move(Next, Live);
                return null;
            }

            string from;
            OpenForWriting();

            // Without a pool: when this closes, SQLite puts everything into the one file and removes the -wal.
            await using (var db = open(ConnectionString(Live, pooling: false)))
            {
                await WalAsync(db, ct);
                switch (await StateOfAsync(db, ct))
                {
                    case DatabaseState.Unknown:
                        throw new DatabaseStartException(
                            "This database was changed by a newer Tokama. Set the image line in compose.yaml to that version and start it "
                            + $"again, or put back the copy made before the update: its name starts with before-. {_restore}");
                    case DatabaseState.Current:
                        return null;
                }

                step = Step.Update;
                from = await RunningVersionAsync(db, ct);
                await CopyToNextAsync(db, ct);
            }

            var closed = Stamp();
            await MigrateAsync(ct);
            return Replace(from, closed);
        }
        catch (Exception e) when (e is not DatabaseStartException and not OperationCanceledException)
        {
            LogFailed(logger, e.GetType().Name, SqliteCode(e), _migration);
            throw new DatabaseStartException(Text(step, e));
        }
        finally
        {
            // A file that did not take its place would only hold disk space.
            TryDelete(Next, Next + "-wal", Next + "-shm", Next + "-journal");
        }
    }

    /// <summary>
    /// Why the live file could not be read. Only a damaged file (SQLITE_CORRUPT, SQLITE_NOTADB) gets the advice to put
    /// a copy back: that advice deletes the -wal, which can hold the newest data.
    /// </summary>
    private static string Unreadable(SqliteException e) => e.SqliteErrorCode switch
    {
        5 or 6 => _inUse,
        11 or 26 => string.Create(CultureInfo.InvariantCulture, $"tokama.db can't be read (SQLite code {e.SqliteErrorCode}). {_restore}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{CannotUseFiles} (SQLite code {e.SqliteErrorCode})"),
    };

    private static int SqliteCode(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is SqliteException sqlite)
            {
                return sqlite.SqliteErrorCode;
            }
        }

        return 0;
    }

    /// <summary>SQLITE_FULL, or ENOSPC from a file that the app writes itself.</summary>
    internal static bool IsDiskFull(Exception e) =>
        SqliteCode(e) == 13 || (e is IOException && e.HResult is 28 or unchecked((int)0x80070070));

    private static string Text(Step step, Exception e)
    {
        var full = IsDiskFull(e);
        return step switch
        {
            Step.Update when full => $"The disk is full. {_goBack}",
            Step.Update when SqliteCode(e) is 5 or 6 => $"{_inUse} {_goBack}",
            Step.Update => $"The update of the database failed. {_goBack}",
            Step.Create when full => "The disk is full, so no database was made. Free some space and start again.",
            Step.Create => "The database could not be made. Check the data folder.",
            _ when full => "The disk is full. Free some space and start again.",
            _ when e is SqliteException sqlite => Unreadable(sqlite),
            _ when e is IOException io && DataFolderLock.IsHeld(io) => _inUse,
            _ => CannotUseFiles,
        };
    }

    private static async Task<DatabaseState> StateOfAsync(DbContext db, CancellationToken ct)
    {
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        if (applied.Any(m => !known.Contains(m)))
        {
            return DatabaseState.Unknown;
        }

        return applied.Count == known.Count ? DatabaseState.Current : DatabaseState.Pending;
    }

    private static async Task WalAsync(DbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL";
        if (await command.ExecuteScalarAsync(ct) is not "wal")
        {
            throw new DatabaseStartException("The data folder must be on a local disk: SQLite can't use WAL there.");
        }
    }

    private static async Task<bool> HasVersionsAsync(DbContext db, CancellationToken ct) =>
        (await db.Database
            .SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM pragma_table_info('updates') WHERE name IN ('running_version', 'previous_version')")
            .ToListAsync(ct))[0] == 2;

    /// <summary>
    /// Writes a released version that is starting, and keeps the one before it. The only writer of the two: a start with
    /// a migration gets here before the update check does. An update to a version that the last answer did not list also
    /// makes the next request due at once, so that what is new in it can be read.
    /// </summary>
    internal static Task NoteVersionAsync(DbContext db, string version, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            // IS NOT, because <> skips an empty first value.
            """
            UPDATE updates
            SET previous_version = running_version,
                running_version = {0},
                asked_at = CASE WHEN running_version IS NULL OR EXISTS (SELECT 1 FROM releases WHERE version = {0}) THEN asked_at END
            WHERE running_version IS NOT {0}
            """,
            [version],
            ct);

    /// <summary>What <c>updates.running_version</c> says. It becomes part of a file name, so only a version will do.</summary>
    private static async Task<string> RunningVersionAsync(DbContext db, CancellationToken ct)
    {
        if (!await HasVersionsAsync(db, ct))
        {
            return "unknown";
        }

        var found = await db.Database
            .SqlQueryRaw<string>("SELECT running_version AS \"Value\" FROM updates WHERE running_version IS NOT NULL")
            .ToListAsync(ct);
        return found is [var one] ? AppVersion.Parse(one)?.ToString() ?? "unknown" : "unknown";
    }

    /// <summary>
    /// An empty file that only the app's user can read. SQLite gives a new file the usual rights of the process; a file
    /// that is there keeps its own, and the -wal and -shm beside it get the same.
    /// </summary>
    internal static FileStream NewFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = _ownerFile;
        }

        return new FileStream(path, options);
    }

    /// <summary>Makes a folder for copies, open to the app's user only.</summary>
    internal static void MakeFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, _ownerFile | UnixFileMode.UserExecute);
        }
    }

    private static void TryDelete(params string[] paths)
    {
        foreach (var path in paths)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The next start tries again, and refuses when it still can't.
            }
        }
    }

    /// <summary>
    /// Before SQLite does: a file that belongs to somebody else must not come out as a damaged one. Never call it while
    /// this process has the database open, because closing the file would drop SQLite's locks on it.
    /// </summary>
    private void OpenForWriting() => new FileStream(Live, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose();

    private (long Length, DateTime Written) Stamp()
    {
        var file = new FileInfo(Live);
        return (file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// Another program has the live file open, or has written to it since it was copied to the new one. Its -wal beside
    /// the new file would destroy that file, and what it wrote is not in it.
    /// </summary>
    private void ThrowIfInUse((long Length, DateTime Written) closed)
    {
        if (File.Exists(Live + "-wal") || Stamp() != closed)
        {
            throw new DatabaseStartException($"{_inUse} {_goBack}");
        }
    }

    /// <summary>What a start that was killed may have left.</summary>
    private void RemoveLeftovers()
    {
        foreach (var left in new[] { Next, Next + "-wal", Next + "-shm", Next + "-journal" })
        {
            File.Delete(left);
        }

        if (Directory.Exists(Backups))
        {
            foreach (var pattern in (string[])["*.tmp", "*.tmp-journal", "*.tmp-wal", "*.tmp-shm"])
            {
                foreach (var left in Directory.GetFiles(Backups, pattern))
                {
                    File.Delete(left);
                }
            }
        }
    }

    private async Task CreateAsync(CancellationToken ct)
    {
        await NewFile(Next).DisposeAsync();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Next, Pooling = false }.ToString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        // Only before the first table, and before WAL.
        command.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;";
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task CopyToNextAsync(DbContext db, CancellationToken ct)
    {
        var size = (await db.Database
            .SqlQueryRaw<long>("SELECT page_count * page_size AS \"Value\" FROM pragma_page_count, pragma_page_size")
            .ToListAsync(ct))[0];

        // The new file, what a migration may write beside it, and the copy.
        var needed = (3 * size) + _spare;
        var free = (freeSpace ?? (folder => new DriveInfo(folder).AvailableFreeSpace))(Root);
        if (free < needed)
        {
            throw new DatabaseStartException(string.Create(
                CultureInfo.InvariantCulture,
                $"The update needs {needed / 1024 / 1024} MB of free space in the data folder. {_goBack}"));
        }

        await NewFile(Next).DisposeAsync();
        await db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [Next], ct);
    }

    /// <summary>Migrates the new file and writes this version into it, then makes sure it is whole on the disk.</summary>
    private async Task MigrateAsync(CancellationToken ct)
    {
        await using (var db = open(ConnectionString(Next, pooling: false)))
        {
            await WalAsync(db, ct);

            // A migration that was killed may have left EF's lock row, and EF would wait for it forever. Nobody else has
            // this file.
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS \"__EFMigrationsLock\"", ct);
            try
            {
                await db.Database.MigrateAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _migration = await FirstNotAppliedAsync(db, ct);
                throw;
            }

            if ((await db.Database.SqlQueryRaw<string>("SELECT \"table\" AS \"Value\" FROM pragma_foreign_key_check").ToListAsync(ct)).Count > 0)
            {
                throw new InvalidOperationException("The migrated database has broken references.");
            }

            if (version.IsRelease && await HasVersionsAsync(db, ct))
            {
                await NoteVersionAsync(db, version.ToString(), ct);
            }
        }

        if (File.Exists(Next + "-wal"))
        {
            throw new InvalidOperationException("The new database did not close into one file.");
        }

        await using var whole = new FileStream(Next, FileMode.Open, FileAccess.ReadWrite);
        whole.Flush(flushToDisk: true);
    }

    /// <summary>The migration that failed, by its name in this build. Never a name read from the database.</summary>
    private static async Task<string> FirstNotAppliedAsync(DbContext db, CancellationToken ct)
    {
        try
        {
            var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToHashSet(StringComparer.Ordinal);
            return db.Database.GetMigrations().FirstOrDefault(m => !applied.Contains(m)) ?? "none";
        }
#pragma warning disable CA1031 // Only a detail of a log line: the failure that counts is on its way up.
        catch (Exception)
#pragma warning restore CA1031
        {
            return "unknown";
        }
    }

    /// <summary>Keeps the old file as a copy and puts the new one in its place.</summary>
    /// <returns>The name of the copy.</returns>
    private string Replace(string from, (long Length, DateTime Written) closed)
    {
        var name = string.Create(
            CultureInfo.InvariantCulture, $"before-{version}-from-{from}-{time.GetUtcNow():yyyyMMdd-HHmmss}.db");
        var copy = Path.Combine(Backups, name);
        MakeFolder(Backups);
        var copied = false;
        var replaced = false;
        try
        {
            // Not File.Copy: it gives the copy the rights of the file it copies.
            using (var live = File.OpenRead(Live))
            using (var half = NewFile(copy + ".tmp"))
            {
                live.CopyTo(half);
                half.Flush(flushToDisk: true);
            }

            File.Move(copy + ".tmp", copy);
            copied = true;

            // The last moment to look: the migration and the copy take a while.
            ThrowIfInUse(closed);
            File.Move(Next, Live, overwrite: true);
            replaced = true;
        }
        finally
        {
            // Failed starts must not fill the disk with copies of a file that is still there.
            // Only what this start made: a copy of the same name that was there before stays.
            if (!replaced)
            {
                TryDelete(copy + ".tmp");
                if (copied)
                {
                    TryDelete(copy);
                }
            }
        }

        RemoveOldCopies(name);
        return name;
    }

    private void RemoveOldCopies(string justWritten)
    {
        try
        {
            new DatabaseCopies(Root).RemoveOld(justWritten);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The update has worked, so the start goes on. The next night tries again.
            LogOldCopiesStay(logger, e.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Old copies of the database could not be removed: {Error}")]
    private static partial void LogOldCopiesStay(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The database could not be prepared: {Error}, SQLite code {Code}, migration {Migration}")]
    private static partial void LogFailed(ILogger logger, string error, int code, string migration);
}
