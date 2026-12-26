using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "costs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    job_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    units = table.Column<int>(type: "integer", nullable: false),
                    micro_usd = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_costs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "jobs",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    user_name = table.Column<string>(type: "text", nullable: false),
                    scanner = table.Column<string>(type: "text", nullable: false),
                    preset = table.Column<string>(type: "text", nullable: false),
                    mode = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    scanning = table.Column<bool>(type: "boolean", nullable: false),
                    scan_problem = table.Column<string>(type: "text", nullable: true),
                    pages = table.Column<int>(type: "integer", nullable: false),
                    step = table.Column<string>(type: "text", nullable: true),
                    processing_problem = table.Column<string>(type: "text", nullable: true),
                    blank_pages = table.Column<int>(type: "integer", nullable: false),
                    text_source = table.Column<string>(type: "text", nullable: true),
                    mistral_problem = table.Column<string>(type: "text", nullable: true),
                    tesseract_characters = table.Column<int>(type: "integer", nullable: false),
                    tesseract_ms = table.Column<long>(type: "bigint", nullable: false),
                    mistral_characters = table.Column<int>(type: "integer", nullable: false),
                    mistral_pages = table.Column<int>(type: "integer", nullable: false),
                    mistral_ms = table.Column<long>(type: "bigint", nullable: false),
                    analysis_problem = table.Column<string>(type: "text", nullable: true),
                    prompt_version = table.Column<int>(type: "integer", nullable: true),
                    chat_prompt_tokens = table.Column<int>(type: "integer", nullable: false),
                    chat_completion_tokens = table.Column<int>(type: "integer", nullable: false),
                    chat_ms = table.Column<long>(type: "bigint", nullable: false),
                    upload_step = table.Column<string>(type: "text", nullable: true),
                    upload_problem = table.Column<string>(type: "text", nullable: true),
                    upload_detail = table.Column<string>(type: "text", nullable: true),
                    paperless_task_id = table.Column<string>(type: "text", nullable: true),
                    paperless_task_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    paperless_document_id = table.Column<int>(type: "integer", nullable: true),
                    already_in_paperless = table.Column<bool>(type: "boolean", nullable: false),
                    full_text = table.Column<string>(type: "text", nullable: true),
                    cost_micro_usd = table.Column<long>(type: "bigint", nullable: false),
                    created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_jobs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "settings",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    json = table.Column<string>(type: "jsonb", nullable: false),
                    changed_by = table.Column<string>(type: "text", nullable: false),
                    changed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_settings", x => x.key);
                });

            migrationBuilder.CreateIndex(
                name: "ix_costs_time",
                table: "costs",
                column: "time");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_state",
                table: "jobs",
                column: "state");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "costs");

            migrationBuilder.DropTable(
                name: "jobs");

            migrationBuilder.DropTable(
                name: "settings");
        }
    }
}
