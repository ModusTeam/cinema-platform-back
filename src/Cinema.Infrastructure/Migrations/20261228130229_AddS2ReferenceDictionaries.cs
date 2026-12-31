using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinema.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddS2ReferenceDictionaries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "audio_language_id",
                table: "sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "format_technology_id",
                table: "sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "subtitle_language_id",
                table: "sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "original_language_id",
                table: "movies",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "original_title",
                table: "movies",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "countries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_countries", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "languages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_languages", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "movie_countries",
                columns: table => new
                {
                    movie_id = table.Column<Guid>(type: "uuid", nullable: false),
                    country_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_movie_countries", x => new { x.movie_id, x.country_id });
                    table.ForeignKey(
                        name: "fk_movie_countries_countries_country_id",
                        column: x => x.country_id,
                        principalTable: "countries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_movie_countries_movies_movie_id",
                        column: x => x.movie_id,
                        principalTable: "movies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_technologies_name",
                table: "technologies",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sessions_audio_language_id",
                table: "sessions",
                column: "audio_language_id");

            migrationBuilder.CreateIndex(
                name: "ix_sessions_format_technology_id",
                table: "sessions",
                column: "format_technology_id");

            migrationBuilder.CreateIndex(
                name: "ix_sessions_subtitle_language_id",
                table: "sessions",
                column: "subtitle_language_id");

            migrationBuilder.CreateIndex(
                name: "ix_movies_original_language_id",
                table: "movies",
                column: "original_language_id");

            migrationBuilder.CreateIndex(
                name: "ix_countries_code",
                table: "countries",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_languages_code",
                table: "languages",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_movie_countries_country_id",
                table: "movie_countries",
                column: "country_id");

            migrationBuilder.AddForeignKey(
                name: "fk_movies_languages_original_language_id",
                table: "movies",
                column: "original_language_id",
                principalTable: "languages",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_sessions_languages_audio_language_id",
                table: "sessions",
                column: "audio_language_id",
                principalTable: "languages",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_sessions_languages_subtitle_language_id",
                table: "sessions",
                column: "subtitle_language_id",
                principalTable: "languages",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_sessions_technologies_format_technology_id",
                table: "sessions",
                column: "format_technology_id",
                principalTable: "technologies",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_movies_languages_original_language_id",
                table: "movies");

            migrationBuilder.DropForeignKey(
                name: "fk_sessions_languages_audio_language_id",
                table: "sessions");

            migrationBuilder.DropForeignKey(
                name: "fk_sessions_languages_subtitle_language_id",
                table: "sessions");

            migrationBuilder.DropForeignKey(
                name: "fk_sessions_technologies_format_technology_id",
                table: "sessions");

            migrationBuilder.DropTable(
                name: "languages");

            migrationBuilder.DropTable(
                name: "movie_countries");

            migrationBuilder.DropTable(
                name: "countries");

            migrationBuilder.DropIndex(
                name: "ix_technologies_name",
                table: "technologies");

            migrationBuilder.DropIndex(
                name: "ix_sessions_audio_language_id",
                table: "sessions");

            migrationBuilder.DropIndex(
                name: "ix_sessions_format_technology_id",
                table: "sessions");

            migrationBuilder.DropIndex(
                name: "ix_sessions_subtitle_language_id",
                table: "sessions");

            migrationBuilder.DropIndex(
                name: "ix_movies_original_language_id",
                table: "movies");

            migrationBuilder.DropColumn(
                name: "audio_language_id",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "format_technology_id",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "subtitle_language_id",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "original_language_id",
                table: "movies");

            migrationBuilder.DropColumn(
                name: "original_title",
                table: "movies");
        }
    }
}
