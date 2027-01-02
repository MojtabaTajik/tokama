using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;

#pragma warning disable EF1001 // MigrationsAssembly: the only way to add a migration to one start and not to the next.

namespace Tokama.Tests.Shared.Data;

/// <summary>A database of a few tables with its own migrations, for the code that works on any database file.</summary>
internal sealed class SmallContext(DbContextOptions<SmallContext> options) : DbContext(options)
{
    /// <summary>A context as a start makes it, with one more migration when <paramref name="next"/> names one.</summary>
    public static SmallContext Open(string connectionString, Type? next = null)
    {
        ExtraMigrations.Current.Value = next;
        var options = new DbContextOptionsBuilder<SmallContext>()
            .UseSqlite(connectionString)
            .ReplaceService<IMigrationsAssembly, ExtraMigrations>();
        return new SmallContext(options.Options);
    }

    [DbContext(typeof(SmallContext))]
    [Migration("20270101000000_First")]
    private sealed class First : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(
            """
            CREATE TABLE feeds (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT);
            CREATE TABLE picks (id INTEGER PRIMARY KEY, feed_id INTEGER NOT NULL REFERENCES feeds (id));
            CREATE TABLE updates (id INTEGER PRIMARY KEY, running_version TEXT, previous_version TEXT, asked_at INTEGER);
            CREATE TABLE releases (version TEXT PRIMARY KEY);
            INSERT INTO updates (id) VALUES (1);
            INSERT INTO feeds (name) VALUES ('a'), ('b');
            DELETE FROM feeds WHERE id = 2;
            """);
    }

    // The migrations below name no context, so they are part of a database only where a test asks for them.
    [Migration("20990101000000_Good")]
    internal sealed class Good : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE TABLE good (id INTEGER); INSERT INTO good VALUES (1);");
    }

    [Migration("20990101000000_Full")]
    internal sealed class Full : Migration
    {
        // SQLite keeps the limit at the size the file has, so the next page it needs is one too many.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("PRAGMA max_page_count = 1;");
            migrationBuilder.Sql("CREATE TABLE big (x BLOB);");
            migrationBuilder.Sql("INSERT INTO big VALUES (zeroblob(9000000));");
        }
    }

    [Migration("20990101000000_Bad")]
    internal sealed class Bad : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE TABLE good (id INTEGER); SELECT secret_column FROM secret_table;");
    }

    [Migration("20990101000000_BadHalfway")]
    internal sealed class BadHalfway : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE picks;", suppressTransaction: true);
            migrationBuilder.Sql("SELECT secret_column FROM secret_table;");
        }
    }

    [Migration("20990101000000_BadReferences")]
    internal sealed class BadReferences : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("PRAGMA foreign_keys = 0;", suppressTransaction: true);
            migrationBuilder.Sql("INSERT INTO picks (feed_id) VALUES (999);", suppressTransaction: true);
        }
    }

    private sealed class ExtraMigrations(
        ICurrentDbContext context, IDbContextOptions options, IMigrationsIdGenerator ids, IDiagnosticsLogger<DbLoggerCategory.Migrations> logger)
        : MigrationsAssembly(context, options, ids, logger), IMigrationsAssembly
    {
        public static readonly AsyncLocal<Type?> Current = new();

        private readonly Type? _next = Current.Value;

        IReadOnlyDictionary<string, System.Reflection.TypeInfo> IMigrationsAssembly.Migrations
        {
            get
            {
                var all = new SortedDictionary<string, System.Reflection.TypeInfo>(StringComparer.Ordinal);
                foreach (var (id, type) in base.Migrations)
                {
                    all.Add(id, type);
                }

                if (_next is not null)
                {
                    var id = ((MigrationAttribute)Attribute.GetCustomAttribute(_next, typeof(MigrationAttribute))!).Id;
                    all.Add(id, System.Reflection.IntrospectionExtensions.GetTypeInfo(_next));
                }

                return all;
            }
        }
    }
}
