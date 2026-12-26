using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPaperlessImportJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "paperless_import_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<int>(type: "integer", nullable: false),
                    source_namespace = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    plan_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    expected_source_rows = table.Column<int>(type: "integer", nullable: false),
                    expected_documents = table.Column<int>(type: "integer", nullable: false),
                    expected_original_references = table.Column<int>(type: "integer", nullable: false),
                    expected_distinct_originals = table.Column<int>(type: "integer", nullable: false),
                    expected_tag_assignments = table.Column<int>(type: "integer", nullable: false),
                    expected_field_values = table.Column<int>(type: "integer", nullable: false),
                    expected_relationship_references = table.Column<int>(type: "integer", nullable: false),
                    created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_paperless_import_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_paperless_import_jobs_accounts_owner_id",
                        column: x => x.owner_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "paperless_import_checkpoints",
                columns: table => new
                {
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_item_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    source_part = table.Column<int>(type: "integer", nullable: false),
                    expected_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    problem = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    completed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_paperless_import_checkpoints", x => new { x.job_id, x.source_item_id, x.source_part });
                    table.CheckConstraint("ck_paperless_import_checkpoints_source", "btrim(source_item_id) <> '' AND source_part > 0");
                    table.ForeignKey(
                        name: "fk_paperless_import_checkpoints_paperless_import_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "paperless_import_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "paperless_import_issues",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    origin = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    source_id = table.Column<int>(type: "integer", nullable: false),
                    field = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    related_id = table.Column<int>(type: "integer", nullable: true),
                    field_id = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_paperless_import_issues", x => x.id);
                    table.ForeignKey(
                        name: "fk_paperless_import_issues_paperless_import_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "paperless_import_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_paperless_import_checkpoints_job_id_state",
                table: "paperless_import_checkpoints",
                columns: ["job_id", "state"]);

            migrationBuilder.CreateIndex(
                name: "ix_paperless_import_issues_job_id_origin_source_source_id_fiel",
                table: "paperless_import_issues",
                columns: ["job_id", "origin", "source", "source_id", "field", "reason"]);

            migrationBuilder.CreateIndex(
                name: "ix_paperless_import_jobs_owner_id",
                table: "paperless_import_jobs",
                column: "owner_id");

            migrationBuilder.CreateIndex(
                name: "ix_paperless_import_jobs_source_namespace",
                table: "paperless_import_jobs",
                column: "source_namespace",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "paperless_import_checkpoints");

            migrationBuilder.DropTable(
                name: "paperless_import_issues");

            migrationBuilder.DropTable(
                name: "paperless_import_jobs");
        }
    }
}
