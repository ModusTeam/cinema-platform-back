using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PersistCheckoutReplayFailure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "failure_description",
                table: "checkout_attempts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "failure_preview_json",
                table: "checkout_attempts",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "failure_description",
                table: "checkout_attempts");

            migrationBuilder.DropColumn(
                name: "failure_preview_json",
                table: "checkout_attempts");
        }
    }
}
