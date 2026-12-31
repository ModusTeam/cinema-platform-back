using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckoutAttemptGraceSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "grace_minutes",
                table: "checkout_attempts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "issuance_blocked",
                table: "checkout_attempts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "payment_started_at_utc",
                table: "checkout_attempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "policy_version",
                table: "checkout_attempts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "grace_minutes",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "issuance_blocked",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "payment_started_at_utc",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "policy_version",
                table: "checkout_attempts");
        }
    }
}
