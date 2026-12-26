using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCorrectionReuse : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "correction_rules",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<int>(type: "integer", nullable: false),
                    household_visible = table.Column<bool>(type: "boolean", nullable: false),
                    target = table.Column<string>(type: "text", nullable: false),
                    target_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    match = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    replacement = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    reason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_correction_rules", x => x.id);
                    table.CheckConstraint("ck_correction_rules_target", "target IN ('Title', 'Date', 'Correspondent', 'DocumentType', 'Tag', 'CustomField')\nAND btrim(match) <> '' AND btrim(replacement) <> ''\nAND (target = 'CustomField' AND btrim(target_name) <> ''\n     OR target <> 'CustomField' AND btrim(target_name) = '')");
                    table.ForeignKey(
                        name: "fk_correction_rules_accounts_owner_id",
                        column: x => x.owner_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_correction_rules_owner_id",
                table: "correction_rules",
                column: "owner_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "correction_rules");
        }
    }
}
