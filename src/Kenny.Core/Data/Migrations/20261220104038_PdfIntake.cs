using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class PdfIntake : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "exact_duplicate",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "original_file_name",
                table: "jobs",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "original_sha256",
                table: "jobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source",
                table: "jobs",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_original_sha256",
                table: "jobs",
                column: "original_sha256");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_jobs_original_sha256",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "exact_duplicate",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "original_file_name",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "original_sha256",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "source",
                table: "jobs");
        }
    }
}
