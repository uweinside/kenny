using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class ShareAiTaskCapabilities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "job_id",
                table: "costs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32);

            migrationBuilder.AddColumn<Guid>(
                name: "document_id",
                table: "costs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "model",
                table: "costs",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "unknown");

            migrationBuilder.AddColumn<string>(
                name: "provider",
                table: "costs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "Mistral");

            migrationBuilder.AddColumn<bool>(
                name: "reserved",
                table: "costs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "task_run_id",
                table: "costs",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ai_task_runs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    job_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    document_id = table.Column<Guid>(type: "uuid", nullable: true),
                    source = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    source_item_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    source_part = table.Column<int>(type: "integer", nullable: true),
                    provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    prompt_version = table.Column<int>(type: "integer", nullable: false),
                    check_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    outcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    requests = table.Column<int>(type: "integer", nullable: false),
                    prompt_tokens = table.Column<int>(type: "integer", nullable: false),
                    completion_tokens = table.Column<int>(type: "integer", nullable: false),
                    micro_usd = table.Column<long>(type: "bigint", nullable: false),
                    started = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_task_runs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ai_task_checks",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    task_run_id = table.Column<long>(type: "bigint", nullable: false),
                    check = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    target = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    decision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_task_checks", x => x.id);
                    table.ForeignKey(
                        name: "fk_ai_task_checks_ai_task_runs_task_run_id",
                        column: x => x.task_run_id,
                        principalTable: "ai_task_runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_costs_task_run_id",
                table: "costs",
                column: "task_run_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_task_checks_task_run_id",
                table: "ai_task_checks",
                column: "task_run_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_task_runs_document_id",
                table: "ai_task_runs",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_task_runs_job_id",
                table: "ai_task_runs",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_task_runs_started",
                table: "ai_task_runs",
                column: "started");

            migrationBuilder.AddForeignKey(
                name: "fk_costs_ai_task_runs_task_run_id",
                table: "costs",
                column: "task_run_id",
                principalTable: "ai_task_runs",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_costs_ai_task_runs_task_run_id",
                table: "costs");

            migrationBuilder.DropTable(
                name: "ai_task_checks");

            migrationBuilder.DropTable(
                name: "ai_task_runs");

            migrationBuilder.DropIndex(
                name: "ix_costs_task_run_id",
                table: "costs");

            migrationBuilder.DropColumn(
                name: "document_id",
                table: "costs");

            migrationBuilder.DropColumn(
                name: "model",
                table: "costs");

            migrationBuilder.DropColumn(
                name: "provider",
                table: "costs");

            migrationBuilder.DropColumn(
                name: "reserved",
                table: "costs");

            migrationBuilder.DropColumn(
                name: "task_run_id",
                table: "costs");

            migrationBuilder.AlterColumn<string>(
                name: "job_id",
                table: "costs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldNullable: true);
        }
    }
}
