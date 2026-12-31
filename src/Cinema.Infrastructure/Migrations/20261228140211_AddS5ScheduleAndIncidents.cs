using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddS5ScheduleAndIncidents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_sessions_end_time_id",
                table: "sessions");

            migrationBuilder.AddColumn<DateTime>(
                name: "used_at_utc",
                table: "tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "was_used_before_refund",
                table: "tickets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "cleaning_minutes",
                table: "sessions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "movie_duration_minutes",
                table: "sessions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "pre_show_minutes",
                table: "sessions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "sales_open_at",
                table: "sessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "session_incidents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    incident_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    original_end_time_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    original_occupancy_end_time_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    resolved_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    resolved_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resumed_end_time_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    resumed_occupancy_end_time_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_session_incidents", x => x.id);
                    table.ForeignKey(
                        name: "fk_session_incidents_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_sessions_end_time_id",
                table: "sessions",
                columns: new[] { "end_time", "id" },
                filter: "end_time IS NOT NULL AND status IN (0,1,2,5)");

            migrationBuilder.CreateIndex(
                name: "ix_session_incidents_resolution",
                table: "session_incidents",
                column: "resolution");

            migrationBuilder.CreateIndex(
                name: "ix_session_incidents_session_id_occurred_at_utc",
                table: "session_incidents",
                columns: new[] { "session_id", "occurred_at_utc" });

            // S5 #16-17: Enforce non-overlapping [start_time, occupancy_end_time) per hall at DB level (excluding Cancelled=3).
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS btree_gist;");
            migrationBuilder.Sql("""
                ALTER TABLE sessions
                ADD CONSTRAINT no_overlapping_sessions
                EXCLUDE USING gist (
                    hall_id WITH =,
                    tstzrange(start_time, occupancy_end_time, '[)') WITH &&
                ) WHERE (status <> 3);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE sessions DROP CONSTRAINT IF EXISTS no_overlapping_sessions;");

            migrationBuilder.DropTable(
                name: "session_incidents");

            migrationBuilder.DropIndex(
                name: "ix_sessions_end_time_id",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "used_at_utc",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "was_used_before_refund",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "cleaning_minutes",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "movie_duration_minutes",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "pre_show_minutes",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "sales_open_at",
                table: "sessions");

            migrationBuilder.CreateIndex(
                name: "ix_sessions_end_time_id",
                table: "sessions",
                columns: new[] { "end_time", "id" },
                filter: "end_time IS NOT NULL AND status IN (0,1,2)");
        }
    }
}
