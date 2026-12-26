using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class SearchImportedSourceText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "search_text",
                table: "documents",
                type: "text",
                nullable: false,
                computedColumnSql: "title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', '')",
                stored: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldComputedColumnSql: "title || ' ' || summary",
                oldStored: true);

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_german",
                table: "documents",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.german'::regconfig, title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', ''))",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldComputedColumnSql: "to_tsvector('pg_catalog.german'::regconfig, title || ' ' || summary)",
                oldStored: true);

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_english",
                table: "documents",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.english'::regconfig, title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', ''))",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldComputedColumnSql: "to_tsvector('pg_catalog.english'::regconfig, title || ' ' || summary)",
                oldStored: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "search_text",
                table: "documents",
                type: "text",
                nullable: false,
                computedColumnSql: "title || ' ' || summary",
                stored: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldComputedColumnSql: "title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', '')",
                oldStored: true);

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_german",
                table: "documents",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.german'::regconfig, title || ' ' || summary)",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldComputedColumnSql: "to_tsvector('pg_catalog.german'::regconfig, title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', ''))",
                oldStored: true);

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_english",
                table: "documents",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.english'::regconfig, title || ' ' || summary)",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldComputedColumnSql: "to_tsvector('pg_catalog.english'::regconfig, title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', ''))",
                oldStored: true);
        }
    }
}
