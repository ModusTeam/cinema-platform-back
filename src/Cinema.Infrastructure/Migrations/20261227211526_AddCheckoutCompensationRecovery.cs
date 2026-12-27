using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckoutCompensationRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "compensation_attempts",
                table: "checkout_attempts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "last_compensation_error",
                table: "checkout_attempts",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "next_recovery_at_utc",
                table: "checkout_attempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_checkout_attempts_debit_state_next_recovery_at_utc",
                table: "checkout_attempts",
                columns: new[] { "debit_state", "next_recovery_at_utc" },
                filter: "closed_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_checkout_attempts_debit_state_next_recovery_at_utc",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "compensation_attempts",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "last_compensation_error",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "next_recovery_at_utc",
                table: "checkout_attempts");
        }
    }
}
