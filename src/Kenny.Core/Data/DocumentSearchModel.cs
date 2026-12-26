using Kenny.Core.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NpgsqlTypes;

namespace Kenny.Core.Data;

internal static class DocumentSearchModel
{
    public static void Configure(ModelBuilder model)
    {
        model.HasPostgresExtension("pg_trgm");
        model.HasPostgresExtension("vector");
        const string metadata = "title || ' ' || summary || ' ' || coalesce(source_metadata_json ->> 'Content', '')";
        var documents = model.Entity<Document>();
        documents.Property<string>("search_text").HasComputedColumnSql(metadata, stored: true).IsRequired();
        ConfigureText(documents, "search_text", metadata, "documents");
        ConfigureText(model.Entity<DocumentPageText>(), nameof(DocumentPageText.Text), "text", "document_page_texts");
        model.Entity<Document>().HasIndex(d => new { d.DocumentDate, d.Id });
        model.Entity<DocumentFieldValue>().HasIndex(f => new { f.FieldId, f.WholeNumber })
            .HasFilter("whole_number IS NOT NULL");
        model.Entity<DocumentFieldValue>().HasIndex(f => new { f.FieldId, f.Currency, f.Number })
            .HasFilter("number IS NOT NULL");
        model.HasDbFunction(() => Passage("", "", ""));
    }

    static void ConfigureText<T>(EntityTypeBuilder<T> entity, string text, string source, string table) where T : class
    {
        foreach (var language in new[] { "german", "english" })
        {
            var vector = $"search_{language}";
            entity.Property<NpgsqlTsVector>(vector)
                .HasComputedColumnSql($"to_tsvector('pg_catalog.{language}'::regconfig, {source})", stored: true)
                .IsRequired();
            entity.HasIndex(vector).HasDatabaseName($"ix_{table}_{vector}").HasMethod("gin");
        }

        entity.HasIndex(text).HasDatabaseName($"ix_{table}_search_trgm").HasMethod("gin").HasOperators("gin_trgm_ops");
    }

    [DbFunction("kenny_search_passage")]
    public static string? Passage(string body, string term, string mode) =>
        throw new InvalidOperationException("Search passages are generated in PostgreSQL.");
}
