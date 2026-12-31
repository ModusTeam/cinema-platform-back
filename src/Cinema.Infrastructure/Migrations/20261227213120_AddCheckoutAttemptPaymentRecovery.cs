using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckoutAttemptPaymentRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "payment_key",
                table: "checkout_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "payment_state",
                table: "checkout_attempts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "provider_payment_id",
                table: "checkout_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "provider_refund_id",
                table: "checkout_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "technical_refund_key",
                table: "checkout_attempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "payment_key",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "payment_state",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "provider_payment_id",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "provider_refund_id",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "technical_refund_key",
                table: "checkout_attempts");
        }
    }
}
