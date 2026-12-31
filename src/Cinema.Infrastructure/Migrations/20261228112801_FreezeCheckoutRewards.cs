using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FreezeCheckoutRewards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "reward_released",
                table: "checkout_attempts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "reward_snapshot_id",
                table: "checkout_attempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reward_snapshot_json",
                table: "checkout_attempts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "reward_started_at_utc",
                table: "checkout_attempts",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "reward_released",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "reward_snapshot_id",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "reward_snapshot_json",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "reward_started_at_utc",
                table: "checkout_attempts");
        }
    }
}
