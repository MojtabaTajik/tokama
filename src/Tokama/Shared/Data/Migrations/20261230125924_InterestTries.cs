using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokama.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class InterestTries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "author",
                table: "pick_quiz_articles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "try_text",
                table: "pick_quiz_articles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "interest_tries",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    quiz_id = table.Column<long>(type: "INTEGER", nullable: false),
                    text = table.Column<string>(type: "TEXT", nullable: false),
                    base_id = table.Column<long>(type: "INTEGER", nullable: false),
                    baseline_id = table.Column<long>(type: "INTEGER", nullable: true),
                    status = table.Column<string>(type: "TEXT", nullable: false),
                    error_kind = table.Column<string>(type: "TEXT", nullable: true),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    due_at = table.Column<long>(type: "INTEGER", nullable: true),
                    locked_until = table.Column<long>(type: "INTEGER", nullable: true),
                    called_at = table.Column<long>(type: "INTEGER", nullable: true),
                    finished_at = table.Column<long>(type: "INTEGER", nullable: true),
                    closed_at = table.Column<long>(type: "INTEGER", nullable: true),
                    provider = table.Column<string>(type: "TEXT", nullable: false),
                    model = table.Column<string>(type: "TEXT", nullable: false),
                    input_tokens = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    output_tokens = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    cache_read_tokens = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    cache_write_tokens = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    cost_usd = table.Column<decimal>(type: "TEXT", precision: 12, scale: 6, nullable: false, defaultValue: 0m),
                    picks = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_interest_tries", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_interest_tries_due_at",
                table: "interest_tries",
                column: "due_at",
                filter: "due_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "interest_tries");

            migrationBuilder.DropColumn(
                name: "author",
                table: "pick_quiz_articles");

            migrationBuilder.DropColumn(
                name: "try_text",
                table: "pick_quiz_articles");
        }
    }
}
