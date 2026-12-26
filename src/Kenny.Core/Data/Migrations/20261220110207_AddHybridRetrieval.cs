using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Pgvector;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddHybridRetrieval : Migration
    {
        static readonly string[] SourceColumns = ["document_id", "source_id", "model"];
        static readonly string[] CosineOperators = ["vector_cosine_ops"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,")
                .Annotation("Npgsql:PostgresExtension:vector", ",,")
                .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");

            migrationBuilder.CreateTable(
                name: "document_embeddings",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    page_id = table.Column<Guid>(type: "uuid", nullable: true),
                    engine = table.Column<string>(type: "text", nullable: true),
                    source_id = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    document_revision = table.Column<int>(type: "integer", nullable: false),
                    vector = table.Column<Vector>(type: "vector(1024)", nullable: false),
                    indexed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_embeddings", x => x.id);
                    table.CheckConstraint("ck_document_embeddings_source", "(page_id IS NULL AND engine IS NULL AND source_id = 'metadata') OR (page_id IS NOT NULL AND engine IS NOT NULL AND source_id <> 'metadata')");
                    table.ForeignKey(
                        name: "fk_document_embeddings_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_document_embeddings_document_id_source_id_model",
                table: "document_embeddings",
                columns: SourceColumns,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_document_embeddings_model",
                table: "document_embeddings",
                column: "model");

            migrationBuilder.CreateIndex(
                name: "ix_document_embeddings_vector",
                table: "document_embeddings",
                column: "vector")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", CosineOperators);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_embeddings");

            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,")
                .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,")
                .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
        }
    }
}
