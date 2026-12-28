using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tokama.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class DigestsWithoutProfile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Two profiles may have held a schedule, and may have picked one item. The rows go before the new keys; what
            // hangs on a digest (its picks and ratings, what was sent and left out, its emails) goes with it.
            migrationBuilder.Sql("DELETE FROM feedback_events; DELETE FROM digests; DELETE FROM schedules;");

            migrationBuilder.DropForeignKey(
                name: "fk_digests_profiles_profile_id",
                table: "digests");

            migrationBuilder.DropForeignKey(
                name: "fk_feedback_events_profiles_profile_id",
                table: "feedback_events");

            migrationBuilder.DropForeignKey(
                name: "fk_picks_profiles_profile_id",
                table: "picks");

            migrationBuilder.DropForeignKey(
                name: "fk_schedules_profiles_profile_id",
                table: "schedules");

            migrationBuilder.DropPrimaryKey(
                name: "pk_schedules",
                table: "schedules");

            migrationBuilder.DropIndex(
                name: "ix_picks_item_id",
                table: "picks");

            migrationBuilder.DropIndex(
                name: "ix_picks_profile_id_item_id",
                table: "picks");

            migrationBuilder.DropIndex(
                name: "ix_feedback_events_profile_id_created_at",
                table: "feedback_events");

            migrationBuilder.DropIndex(
                name: "ix_digests_profile_id_started_at",
                table: "digests");

            migrationBuilder.DropColumn(
                name: "profile_id",
                table: "schedules");

            migrationBuilder.DropColumn(
                name: "profile_id",
                table: "picks");

            migrationBuilder.DropColumn(
                name: "profile_id",
                table: "feedback_events");

            migrationBuilder.DropColumn(
                name: "profile_id",
                table: "digests");

            migrationBuilder.AddColumn<short>(
                name: "id",
                table: "schedules",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddPrimaryKey(
                name: "pk_schedules",
                table: "schedules",
                column: "id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_schedules_one_row",
                table: "schedules",
                sql: "id = 1");

            migrationBuilder.CreateIndex(
                name: "ix_picks_item_id",
                table: "picks",
                column: "item_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_feedback_events_created_at",
                table: "feedback_events",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_digests_started_at",
                table: "digests",
                column: "started_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new System.NotSupportedException("The profile of each schedule, digest, pick and rating is gone.");
    }
}
