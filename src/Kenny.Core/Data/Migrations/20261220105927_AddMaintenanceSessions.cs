using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "maintenance_sessions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<int>(type: "integer", nullable: false),
                    visible_document_count = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_maintenance_sessions", x => x.id);
                    table.ForeignKey(
                        name: "fk_maintenance_sessions_accounts_owner_id",
                        column: x => x.owner_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_session_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    suggestion_id = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    impact = table.Column<string>(type: "text", nullable: false),
                    impact_score = table.Column<int>(type: "integer", nullable: false),
                    rank = table.Column<int>(type: "integer", nullable: false),
                    document_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    evidence_json = table.Column<string>(type: "jsonb", nullable: false),
                    decision = table.Column<string>(type: "text", nullable: true),
                    state = table.Column<string>(type: "text", nullable: false),
                    decided = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    stop_after = table.Column<bool>(type: "boolean", nullable: false),
                    problem = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_maintenance_session_items", x => x.id);
                    table.ForeignKey(
                        name: "fk_maintenance_session_items_maintenance_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "maintenance_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_session_changes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    draft_json = table.Column<string>(type: "jsonb", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    correction_revision = table.Column<int>(type: "integer", nullable: true),
                    completed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_maintenance_session_changes", x => x.id);
                    table.ForeignKey(
                        name: "fk_maintenance_session_changes_maintenance_session_items_item_",
                        column: x => x.item_id,
                        principalTable: "maintenance_session_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_session_changes_item_id_document_id",
                table: "maintenance_session_changes",
                columns: ["item_id", "document_id"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_session_items_session_id_rank",
                table: "maintenance_session_items",
                columns: ["session_id", "rank"],
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_sessions_owner_id_state_updated",
                table: "maintenance_sessions",
                columns: ["owner_id", "state", "updated"]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "maintenance_session_changes");

            migrationBuilder.DropTable(
                name: "maintenance_session_items");

            migrationBuilder.DropTable(
                name: "maintenance_sessions");
        }
    }
}
