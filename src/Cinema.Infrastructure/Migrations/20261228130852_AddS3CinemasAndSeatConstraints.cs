using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddS3CinemasAndSeatConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_seats_hall_id",
                table: "seats");

            migrationBuilder.DropIndex(
                name: "ix_halls_name",
                table: "halls");

            migrationBuilder.AddColumn<Guid>(
                name: "cinema_id",
                table: "halls",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "physical_capacity",
                table: "halls",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql(
                "UPDATE halls h SET physical_capacity = COALESCE((SELECT COUNT(*) FROM seats s WHERE s.hall_id = h.id), h.total_capacity);");

            migrationBuilder.CreateTable(
                name: "cinemas",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    city = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    address = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    time_zone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: "Europe/Kyiv"),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cinemas", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_seats_hall_id_grid_x_grid_y",
                table: "seats",
                columns: new[] { "hall_id", "grid_x", "grid_y" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_seats_hall_id_row_label_number",
                table: "seats",
                columns: new[] { "hall_id", "row_label", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_halls_cinema_id_name",
                table: "halls",
                columns: new[] { "cinema_id", "name" },
                unique: true,
                filter: "cinema_id IS NOT NULL AND is_active = true");

            migrationBuilder.CreateIndex(
                name: "ix_halls_name_legacy",
                table: "halls",
                column: "name",
                unique: true,
                filter: "cinema_id IS NULL AND is_active = true");

            migrationBuilder.CreateIndex(
                name: "ix_cinemas_name_city",
                table: "cinemas",
                columns: new[] { "name", "city" },
                unique: true,
                filter: "is_active = true");

            migrationBuilder.AddForeignKey(
                name: "fk_halls_cinemas_cinema_id",
                table: "halls",
                column: "cinema_id",
                principalTable: "cinemas",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_halls_cinemas_cinema_id",
                table: "halls");

            migrationBuilder.DropTable(
                name: "cinemas");

            migrationBuilder.DropIndex(
                name: "ix_seats_hall_id_grid_x_grid_y",
                table: "seats");

            migrationBuilder.DropIndex(
                name: "ix_seats_hall_id_row_label_number",
                table: "seats");

            migrationBuilder.DropIndex(
                name: "ix_halls_cinema_id_name",
                table: "halls");

            migrationBuilder.DropIndex(
                name: "ix_halls_name_legacy",
                table: "halls");

            migrationBuilder.DropColumn(
                name: "cinema_id",
                table: "halls");

            migrationBuilder.DropColumn(
                name: "physical_capacity",
                table: "halls");

            migrationBuilder.CreateIndex(
                name: "ix_seats_hall_id",
                table: "seats",
                column: "hall_id");

            migrationBuilder.CreateIndex(
                name: "ix_halls_name",
                table: "halls",
                column: "name",
                unique: true);
        }
    }
}
