using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class RetainImportedSourceMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "source_metadata_json",
                table: "documents",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "source_metadata_json",
                table: "documents");
        }
    }
}
