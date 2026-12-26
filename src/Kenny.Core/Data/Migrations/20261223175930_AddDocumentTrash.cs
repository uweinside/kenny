using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDocumentTrash : Migration
    {
        private static readonly string[] SourceColumns = ["source", "source_item_id", "source_part"];
        private static readonly string[] RemovalColumns = ["kind", "key"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "trashed_at",
                table: "documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "document_source_tombstones",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_item_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    source_part = table.Column<int>(type: "integer", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_source_tombstones", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "pending_removals",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    recorded = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pending_removals", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_documents_trashed_at",
                table: "documents",
                column: "trashed_at");

            migrationBuilder.CreateIndex(
                name: "ix_document_source_tombstones_source_source_item_id_source_part",
                table: "document_source_tombstones",
                columns: SourceColumns,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_pending_removals_kind_key",
                table: "pending_removals",
                columns: RemovalColumns,
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_source_tombstones");

            migrationBuilder.DropTable(
                name: "pending_removals");

            migrationBuilder.DropIndex(
                name: "ix_documents_trashed_at",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "trashed_at",
                table: "documents");
        }
    }
}
