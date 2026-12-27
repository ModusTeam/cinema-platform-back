using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckoutAttemptDebitTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "amount_to_pay",
                table: "checkout_attempts",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "charge_currency",
                table: "checkout_attempts",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "debit_key",
                table: "checkout_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "debit_points",
                table: "checkout_attempts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "debit_state",
                table: "checkout_attempts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "refund_key",
                table: "checkout_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "amount_to_pay",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "charge_currency",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "debit_key",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "debit_points",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "debit_state",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "refund_key",
                table: "checkout_attempts");
        }
    }
}
