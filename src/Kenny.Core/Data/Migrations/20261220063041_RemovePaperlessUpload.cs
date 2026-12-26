using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemovePaperlessUpload : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Jobs caught in an upload, or failed in one, go back to the review: those states and their columns are gone
            // (decision 24). Run before the columns are dropped.
            migrationBuilder.Sql("UPDATE jobs SET state = 'Review' WHERE state IN ('Uploading', 'Finishing') OR (state = 'Failed' AND upload_problem IS NOT NULL);");

            migrationBuilder.DropColumn(
                name: "already_in_paperless",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "full_text",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "paperless_document_id",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "paperless_task_id",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "paperless_task_since",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_detail",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_problem",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_step",
                table: "jobs");

            migrationBuilder.AddColumn<string>(
                name: "reviewed_by",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "reviewed",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "reviewed_by",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "reviewed",
                table: "jobs");

            migrationBuilder.AddColumn<bool>(
                name: "already_in_paperless",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "full_text",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paperless_document_id",
                table: "jobs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "paperless_task_id",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "paperless_task_since",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upload_detail",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upload_problem",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upload_step",
                table: "jobs",
                type: "text",
                nullable: true);
        }
    }
}
