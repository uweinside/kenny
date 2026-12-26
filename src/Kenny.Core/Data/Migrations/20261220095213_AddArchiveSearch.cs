using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Kenny.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddArchiveSearch : Migration
    {
        private static readonly string[] DateColumns = ["document_date", "id"];
        private static readonly string[] WholeNumberColumns = ["field_id", "whole_number"];
        private static readonly string[] NumberColumns = ["field_id", "currency", "number"];
        private static readonly string[] TrigramOperators = ["gin_trgm_ops"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,");

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_english",
                table: "documents",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.english'::regconfig, title || ' ' || summary)",
                stored: true);

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_german",
                table: "documents",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.german'::regconfig, title || ' ' || summary)",
                stored: true);

            migrationBuilder.AddColumn<string>(
                name: "search_text",
                table: "documents",
                type: "text",
                nullable: false,
                computedColumnSql: "title || ' ' || summary",
                stored: true);

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_english",
                table: "document_page_texts",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.english'::regconfig, text)",
                stored: true);

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_german",
                table: "document_page_texts",
                type: "tsvector",
                nullable: false,
                computedColumnSql: "to_tsvector('pg_catalog.german'::regconfig, text)",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "ix_documents_document_date_id",
                table: "documents",
                columns: DateColumns);

            migrationBuilder.CreateIndex(
                name: "ix_documents_search_english",
                table: "documents",
                column: "search_english")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_documents_search_german",
                table: "documents",
                column: "search_german")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_documents_search_trgm",
                table: "documents",
                column: "search_text")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", TrigramOperators);

            migrationBuilder.CreateIndex(
                name: "ix_document_page_texts_search_english",
                table: "document_page_texts",
                column: "search_english")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_document_page_texts_search_german",
                table: "document_page_texts",
                column: "search_german")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_document_page_texts_search_trgm",
                table: "document_page_texts",
                column: "text")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", TrigramOperators);

            migrationBuilder.CreateIndex(
                name: "ix_document_field_values_field_id_currency_number",
                table: "document_field_values",
                columns: NumberColumns,
                filter: "number IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_document_field_values_field_id_whole_number",
                table: "document_field_values",
                columns: WholeNumberColumns,
                filter: "whole_number IS NOT NULL");

            // Reserve the two span delimiters even when the archived text contains control characters.
            migrationBuilder.Sql("""
                CREATE FUNCTION kenny_search_passage(body text, term text, mode text) RETURNS text
                LANGUAGE plpgsql STABLE STRICT PARALLEL SAFE AS $$
                DECLARE
                    clean text := translate(body, chr(1) || chr(2), '  ');
                    start_at integer;
                    match_length integer;
                    context_start integer;
                    context_end integer;
                    config regconfig;
                BEGIN
                    IF mode IN ('german', 'english') THEN
                        config := ('pg_catalog.' || mode)::regconfig;
                        RETURN ts_headline(config, clean, plainto_tsquery(config, term),
                            'MaxFragments=1, MinWords=5, MaxWords=25, StartSel="' || chr(1) ||
                            '", StopSel="' || chr(2) || '"');
                    ELSIF mode = 'partial' THEN
                        start_at := strpos(lower(clean), lower(term));
                        match_length := char_length(term);
                    ELSE
                        SELECT position, char_length(part) INTO start_at, match_length
                        FROM (
                            SELECT parts[1] AS part,
                                1 + coalesce(sum(char_length(parts[1])) OVER (
                                    ORDER BY n ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0) AS position
                            FROM regexp_matches(clean, '[[:alnum:]]+|[^[:alnum:]]+', 'g')
                                WITH ORDINALITY AS tokens(parts, n)
                        ) AS words
                        WHERE part ~ '^[[:alnum:]]'
                        ORDER BY strict_word_similarity(term, part) DESC, position
                        LIMIT 1;
                    END IF;

                    IF start_at IS NULL OR start_at = 0 THEN
                        RETURN left(clean, 100);
                    END IF;
                    context_start := greatest(1, start_at - 50);
                    context_end := start_at + match_length + 50;
                    RETURN CASE WHEN context_start > 1 THEN '...' ELSE '' END ||
                        substr(clean, context_start, start_at - context_start) ||
                        chr(1) || substr(clean, start_at, match_length) || chr(2) ||
                        substr(clean, start_at + match_length, 50) ||
                        CASE WHEN context_end <= char_length(clean) THEN '...' ELSE '' END;
                END;
                $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION kenny_search_passage(text, text, text);");

            migrationBuilder.DropIndex(
                name: "ix_documents_document_date_id",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "ix_documents_search_english",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "ix_documents_search_german",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "ix_documents_search_trgm",
                table: "documents");

            migrationBuilder.DropIndex(
                name: "ix_document_page_texts_search_english",
                table: "document_page_texts");

            migrationBuilder.DropIndex(
                name: "ix_document_page_texts_search_german",
                table: "document_page_texts");

            migrationBuilder.DropIndex(
                name: "ix_document_page_texts_search_trgm",
                table: "document_page_texts");

            migrationBuilder.DropIndex(
                name: "ix_document_field_values_field_id_currency_number",
                table: "document_field_values");

            migrationBuilder.DropIndex(
                name: "ix_document_field_values_field_id_whole_number",
                table: "document_field_values");

            migrationBuilder.DropColumn(
                name: "search_english",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "search_german",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "search_text",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "search_english",
                table: "document_page_texts");

            migrationBuilder.DropColumn(
                name: "search_german",
                table: "document_page_texts");

            migrationBuilder.AlterDatabase()
                .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");
        }
    }
}
