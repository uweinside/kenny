using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTagDefinitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "exclusion",
                table: "document_tags",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "mode",
                table: "document_tags",
                type: "text",
                nullable: false,
                defaultValue: "Prefill");

            migrationBuilder.AddColumn<string>(
                name: "reach",
                table: "document_tags",
                type: "text",
                nullable: false,
                defaultValue: "Direct");

            migrationBuilder.AddColumn<string>(
                name: "rule",
                table: "document_tags",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "document_tag_subjects",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    tag_id = table.Column<int>(type: "integer", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    terms = table.Column<string[]>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_tag_subjects", x => x.id);
                    table.ForeignKey(
                        name: "fk_document_tag_subjects_document_tags_tag_id",
                        column: x => x.tag_id,
                        principalTable: "document_tags",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // The rules of the stored OmNom context become Kenny's tag definitions, once (decision 28). A tag that a
            // development reset removed comes back with its rule. The modes follow TagDefinition.ImportedMode: status
            // tags stay manual, and the tax tags OmNom never proposed start as suggestions.
            migrationBuilder.Sql("""
                INSERT INTO document_tags (name, rule)
                SELECT r.key, btrim(regexp_replace(r.value, '\s+', ' ', 'g'))
                FROM settings AS s
                CROSS JOIN LATERAL jsonb_each_text(
                    CASE WHEN jsonb_typeof(s.json -> 'tagregeln') = 'object' THEN s.json -> 'tagregeln' ELSE '{}'::jsonb END)
                    AS r(key, value)
                WHERE s.key = 'archive-context' AND btrim(r.key) <> '' AND char_length(r.key) <= 128
                ON CONFLICT (name) DO UPDATE SET rule = EXCLUDED.rule;
                UPDATE document_tags SET mode = 'Manual' WHERE name IN ('Bezahlt', 'ToDo');
                UPDATE document_tags SET mode = 'Suggest' WHERE name IN ('Steuerrelevant', 'Steuer JJJJ');
                """);

            migrationBuilder.AddCheckConstraint(
                name: "ck_document_tags_mode",
                table: "document_tags",
                sql: "mode IN ('Prefill', 'Suggest', 'Manual')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_document_tags_reach",
                table: "document_tags",
                sql: "reach IN ('Direct', 'Mentioned')");

            migrationBuilder.CreateIndex(
                name: "ix_document_tag_subjects_tag_id_position",
                table: "document_tag_subjects",
                columns: ["tag_id", "position"],
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_tag_subjects");

            migrationBuilder.DropCheckConstraint(
                name: "ck_document_tags_mode",
                table: "document_tags");

            migrationBuilder.DropCheckConstraint(
                name: "ck_document_tags_reach",
                table: "document_tags");

            migrationBuilder.DropColumn(
                name: "exclusion",
                table: "document_tags");

            migrationBuilder.DropColumn(
                name: "mode",
                table: "document_tags");

            migrationBuilder.DropColumn(
                name: "reach",
                table: "document_tags");

            migrationBuilder.DropColumn(
                name: "rule",
                table: "document_tags");
        }
    }
}
