using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddS4PricingVersioningAndTicketSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "base_price_snapshot",
                table: "tickets",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "event_surcharge_snapshot",
                table: "tickets",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "format_surcharge_snapshot",
                table: "tickets",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "pricing_version_snapshot",
                table: "tickets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "standard_price_snapshot",
                table: "tickets",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "created_at_utc",
                table: "pricings",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<decimal>(
                name: "format3d_surcharge",
                table: "pricings",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "is_active",
                table: "pricings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<Guid>(
                name: "parent_pricing_id",
                table: "pricings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "premiere_surcharge",
                table: "pricings",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "special_event_surcharge",
                table: "pricings",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "version",
                table: "pricings",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "requested_loyalty_points",
                table: "checkout_quotes",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "base_price_snapshot",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "event_surcharge_snapshot",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "format_surcharge_snapshot",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "pricing_version_snapshot",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "standard_price_snapshot",
                table: "tickets");

            migrationBuilder.DropColumn(
                name: "created_at_utc",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "format3d_surcharge",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "is_active",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "parent_pricing_id",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "premiere_surcharge",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "special_event_surcharge",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "version",
                table: "pricings");

            migrationBuilder.DropColumn(
                name: "requested_loyalty_points",
                table: "checkout_quotes");
        }
    }
}
