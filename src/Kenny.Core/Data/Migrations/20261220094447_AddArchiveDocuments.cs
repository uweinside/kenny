using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddArchiveDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "correspondents",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_correspondents", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "document_fields",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_fields", x => x.id);
                    table.UniqueConstraint("ak_document_fields_id_kind", x => new { x.id, x.kind });
                    table.CheckConstraint("ck_document_fields_kind", "kind IN ('Text', 'Date', 'WholeNumber', 'Number', 'Boolean', 'Money')");
                });

            migrationBuilder.CreateTable(
                name: "document_tags",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_tags", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "document_types",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_types", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<int>(type: "integer", nullable: false),
                    household_visible = table.Column<bool>(type: "boolean", nullable: false),
                    source = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_item_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    source_part = table.Column<int>(type: "integer", nullable: false),
                    title = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    document_date = table.Column<DateOnly>(type: "date", nullable: true),
                    correspondent_id = table.Column<int>(type: "integer", nullable: true),
                    type_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_documents", x => x.id);
                    table.CheckConstraint("ck_documents_source", "btrim(source) <> '' AND btrim(source_item_id) <> '' AND source_part > 0");
                    table.ForeignKey(
                        name: "fk_documents_accounts_owner_id",
                        column: x => x.owner_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_documents_correspondent_correspondent_id",
                        column: x => x.correspondent_id,
                        principalTable: "correspondents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_documents_document_type_type_id",
                        column: x => x.type_id,
                        principalTable: "document_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "document_assets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    media_type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_assets", x => x.id);
                    table.UniqueConstraint("ak_document_assets_document_id_id", x => new { x.document_id, x.id });
                    table.CheckConstraint("ck_document_assets_reference", "kind IN ('Original', 'ArchivePdf', 'Preview') AND sha256 ~ '^[0-9a-f]{64}$' AND btrim(media_type) <> ''");
                    table.ForeignKey(
                        name: "fk_document_assets_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_field_values",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    field_id = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: true),
                    date = table.Column<DateOnly>(type: "date", nullable: true),
                    whole_number = table.Column<long>(type: "bigint", nullable: true),
                    number = table.Column<decimal>(type: "numeric", nullable: true),
                    boolean = table.Column<bool>(type: "boolean", nullable: true),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_field_values", x => new { x.document_id, x.field_id });
                    table.CheckConstraint("ck_document_field_values_kind", "num_nonnulls(text, date, whole_number, number, boolean) = 1 AND\nCASE kind\n    WHEN 'Text' THEN text IS NOT NULL AND currency IS NULL\n    WHEN 'Date' THEN date IS NOT NULL AND currency IS NULL\n    WHEN 'WholeNumber' THEN whole_number IS NOT NULL AND currency IS NULL\n    WHEN 'Number' THEN number IS NOT NULL AND currency IS NULL\n    WHEN 'Boolean' THEN boolean IS NOT NULL AND currency IS NULL\n    WHEN 'Money' THEN number IS NOT NULL AND currency IS NOT NULL AND currency ~ '^[A-Z]{3}$'\n    ELSE false\nEND");
                    table.ForeignKey(
                        name: "fk_document_field_values_document_fields_field_id_kind",
                        columns: x => new { x.field_id, x.kind },
                        principalTable: "document_fields",
                        principalColumns: ["id", "kind"],
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_document_field_values_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_jobs",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<string>(type: "character varying(32)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_jobs", x => new { x.document_id, x.job_id });
                    table.ForeignKey(
                        name: "fk_document_jobs_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_document_jobs_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_pages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    source_number = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_pages", x => x.id);
                    table.UniqueConstraint("ak_document_pages_document_id_id", x => new { x.document_id, x.id });
                    table.CheckConstraint("ck_document_pages_numbers", "number > 0 AND source_number > 0");
                    table.ForeignKey(
                        name: "fk_document_pages_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_tag_links",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tag_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_tag_links", x => new { x.document_id, x.tag_id });
                    table.ForeignKey(
                        name: "fk_document_tag_links_document_tag_tag_id",
                        column: x => x.tag_id,
                        principalTable: "document_tags",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_document_tag_links_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_asset_pages",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    page_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_asset_pages", x => new { x.document_id, x.asset_id, x.number });
                    table.CheckConstraint("ck_document_asset_pages_number", "number > 0");
                    table.ForeignKey(
                        name: "fk_document_asset_pages_document_assets_document_id_asset_id",
                        columns: x => new { x.document_id, x.asset_id },
                        principalTable: "document_assets",
                        principalColumns: ["document_id", "id"],
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_document_asset_pages_document_pages_document_id_page_id",
                        columns: x => new { x.document_id, x.page_id },
                        principalTable: "document_pages",
                        principalColumns: ["document_id", "id"],
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_page_texts",
                columns: table => new
                {
                    page_id = table.Column<Guid>(type: "uuid", nullable: false),
                    engine = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_page_texts", x => new { x.page_id, x.engine });
                    table.CheckConstraint("ck_document_page_texts_engine", "engine IN ('Tesseract', 'Mistral', 'Embedded')");
                    table.ForeignKey(
                        name: "fk_document_page_texts_document_pages_page_id",
                        column: x => x.page_id,
                        principalTable: "document_pages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_correspondents_name",
                table: "correspondents",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_asset_pages_document_id_asset_id_page_id",
                table: "document_asset_pages",
                columns: ["document_id", "asset_id", "page_id"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_asset_pages_document_id_page_id",
                table: "document_asset_pages",
                columns: ["document_id", "page_id"]);

            migrationBuilder.CreateIndex(
                name: "ix_document_field_values_field_id_kind",
                table: "document_field_values",
                columns: ["field_id", "kind"]);

            migrationBuilder.CreateIndex(
                name: "ix_document_fields_name",
                table: "document_fields",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_jobs_job_id",
                table: "document_jobs",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "ix_document_pages_document_id_number",
                table: "document_pages",
                columns: ["document_id", "number"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_pages_document_id_source_number",
                table: "document_pages",
                columns: ["document_id", "source_number"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_tag_links_tag_id",
                table: "document_tag_links",
                column: "tag_id");

            migrationBuilder.CreateIndex(
                name: "ix_document_tags_name",
                table: "document_tags",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_types_name",
                table: "document_types",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_documents_correspondent_id",
                table: "documents",
                column: "correspondent_id");

            migrationBuilder.CreateIndex(
                name: "ix_documents_owner_id",
                table: "documents",
                column: "owner_id");

            migrationBuilder.CreateIndex(
                name: "ix_documents_source_source_item_id_source_part",
                table: "documents",
                columns: ["source", "source_item_id", "source_part"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_documents_type_id",
                table: "documents",
                column: "type_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_asset_pages");

            migrationBuilder.DropTable(
                name: "document_field_values");

            migrationBuilder.DropTable(
                name: "document_jobs");

            migrationBuilder.DropTable(
                name: "document_page_texts");

            migrationBuilder.DropTable(
                name: "document_tag_links");

            migrationBuilder.DropTable(
                name: "document_assets");

            migrationBuilder.DropTable(
                name: "document_fields");

            migrationBuilder.DropTable(
                name: "document_pages");

            migrationBuilder.DropTable(
                name: "document_tags");

            migrationBuilder.DropTable(
                name: "documents");

            migrationBuilder.DropTable(
                name: "correspondents");

            migrationBuilder.DropTable(
                name: "document_types");
        }
    }
}
