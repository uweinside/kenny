using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Tags;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Data;

internal static class DocumentModel
{
    internal const string SourceKeyIndex = "ix_documents_source_source_item_id_source_part";

    public static void Configure(ModelBuilder model)
    {
        model.Entity<Document>(document =>
        {
            document.ToTable("documents", table => table.HasCheckConstraint("ck_documents_source",
                "btrim(source) <> '' AND btrim(source_item_id) <> '' AND source_part > 0"));
            document.HasOne<Account>().WithMany().HasForeignKey(d => d.OwnerId).OnDelete(DeleteBehavior.Restrict);
            document.HasOne(d => d.Correspondent).WithMany().HasForeignKey(d => d.CorrespondentId).OnDelete(DeleteBehavior.Restrict);
            document.HasOne(d => d.Type).WithMany().HasForeignKey(d => d.TypeId).OnDelete(DeleteBehavior.Restrict);
            document.Property(d => d.Source).HasMaxLength(128);
            document.Property(d => d.SourceItemId).HasMaxLength(256);
            document.Property(d => d.Title).HasMaxLength(128);
            document.Property(d => d.SourceMetadataJson).HasColumnType("jsonb");
            document.Property(d => d.ReviewedBy).HasMaxLength(64);
            document.Property(d => d.Revision).HasDefaultValue(1);
            document.HasIndex(d => new { d.Source, d.SourceItemId, d.SourcePart }).HasDatabaseName(SourceKeyIndex).IsUnique();
            document.HasMany(d => d.Corrections).WithOne().HasForeignKey(c => c.DocumentId).OnDelete(DeleteBehavior.Cascade);
            document.HasMany(d => d.Embeddings).WithOne().HasForeignKey(e => e.DocumentId).OnDelete(DeleteBehavior.Cascade);
            document.HasIndex(d => d.TrashedAt);
            document.HasMany(d => d.Tags).WithMany().UsingEntity("document_tag_links",
                right => right.HasOne(typeof(DocumentTag)).WithMany().HasForeignKey("tag_id"),
                left => left.HasOne(typeof(Document)).WithMany().HasForeignKey("document_id"));
        });

        model.Entity<DocumentJob>(job =>
        {
            job.ToTable("document_jobs");
            job.HasKey(j => new { j.DocumentId, j.JobId });
            job.HasOne<Job>().WithMany().HasForeignKey(j => j.JobId);
        });
        model.Entity<DocumentEmbedding>(embedding =>
        {
            embedding.ToTable("document_embeddings", table => table.HasCheckConstraint(
                "ck_document_embeddings_source",
                "(page_id IS NULL AND engine IS NULL AND source_id = 'metadata') OR " +
                "(page_id IS NOT NULL AND engine IS NOT NULL AND source_id <> 'metadata')"));
            embedding.Property(e => e.SourceId).HasMaxLength(96);
            embedding.Property(e => e.Model).HasMaxLength(256);
            embedding.Property(e => e.Vector).HasColumnType("vector(1024)");
            embedding.HasIndex(e => new { e.DocumentId, e.SourceId, e.Model }).IsUnique();
            embedding.HasIndex(e => e.Model);
            embedding.HasIndex(e => e.Vector).HasMethod("hnsw").HasOperators("vector_cosine_ops");
        });
        model.Entity<DocumentReviewEvidence>(evidence =>
        {
            evidence.ToTable("document_review_evidence");
            evidence.HasOne<Document>().WithMany(d => d.ReviewEvidence).HasForeignKey(e => e.DocumentId);
        });

        model.Entity<DocumentCorrection>(correction =>
        {
            correction.ToTable("document_corrections");
            correction.Property(c => c.Id).ValueGeneratedNever();
            correction.HasIndex(c => new { c.DocumentId, c.Revision }).IsUnique();
            correction.HasOne<Account>().WithMany().HasForeignKey(c => c.ReviewedById).OnDelete(DeleteBehavior.Restrict);
            correction.Property(c => c.ReviewedBy).HasMaxLength(100);
            correction.Property(c => c.BeforeJson).HasColumnType("jsonb");
            correction.Property(c => c.AfterJson).HasColumnType("jsonb");
        });

        model.Entity<DocumentPage>(page =>
        {
            page.ToTable("document_pages", table => table.HasCheckConstraint("ck_document_pages_numbers",
                "number > 0 AND source_number > 0"));
            page.HasAlternateKey(p => new { p.DocumentId, p.Id });
            page.HasIndex(p => new { p.DocumentId, p.Number }).IsUnique();
            page.HasIndex(p => new { p.DocumentId, p.SourceNumber }).IsUnique();
            page.HasMany(p => p.Texts).WithOne().HasForeignKey(t => t.PageId);
        });
        model.Entity<DocumentPageText>(text =>
        {
            text.ToTable("document_page_texts", table => table.HasCheckConstraint("ck_document_page_texts_engine",
                "engine IN ('Tesseract', 'Mistral', 'Embedded')"));
            text.HasKey(t => new { t.PageId, t.Engine });
        });
        model.Entity<DocumentAsset>(asset =>
        {
            asset.ToTable("document_assets", table => table.HasCheckConstraint("ck_document_assets_reference",
                "kind IN ('Original', 'ArchivePdf', 'Preview') AND sha256 ~ '^[0-9a-f]{64}$' AND btrim(media_type) <> ''"));
            asset.Property(a => a.Sha256).HasMaxLength(64);
            asset.Property(a => a.MediaType).HasMaxLength(128);
            asset.HasAlternateKey(a => new { a.DocumentId, a.Id });
            asset.HasMany(a => a.Pages).WithOne()
                .HasForeignKey(p => new { p.DocumentId, p.AssetId })
                .HasPrincipalKey(a => new { a.DocumentId, a.Id });
        });
        model.Entity<DocumentAssetPage>(page =>
        {
            page.ToTable("document_asset_pages", table => table.HasCheckConstraint("ck_document_asset_pages_number", "number > 0"));
            page.HasKey(p => new { p.DocumentId, p.AssetId, p.Number });
            page.HasIndex(p => new { p.DocumentId, p.AssetId, p.PageId }).IsUnique();
            page.HasOne(p => p.Page).WithMany()
                .HasForeignKey(p => new { p.DocumentId, p.PageId })
                .HasPrincipalKey(p => new { p.DocumentId, p.Id });
        });

        model.Entity<Correspondent>(correspondent =>
        {
            correspondent.ToTable("correspondents");
            correspondent.Property(c => c.Name).HasMaxLength(128);
            correspondent.HasIndex(c => c.Name).IsUnique();
        });
        model.Entity<DocumentType>(type =>
        {
            type.ToTable("document_types");
            type.Property(t => t.Name).HasMaxLength(128);
            type.HasIndex(t => t.Name).IsUnique();
        });
        model.Entity<DocumentTag>(tag =>
        {
            tag.ToTable("document_tags", table =>
            {
                table.HasCheckConstraint("ck_document_tags_reach", "reach IN ('Direct', 'Mentioned')");
                table.HasCheckConstraint("ck_document_tags_mode", "mode IN ('Prefill', 'Suggest', 'Manual')");
            });
            tag.Property(t => t.Name).HasMaxLength(128);
            tag.HasIndex(t => t.Name).IsUnique();
            // Existing and newly created vocabulary starts without a definition: no rule, filled in once it has one.
            tag.Property(t => t.Rule).HasDefaultValue("");
            tag.Property(t => t.Exclusion).HasDefaultValue("");
            tag.Property(t => t.Reach).HasDefaultValue(TagReach.Direct);
            tag.Property(t => t.Mode).HasDefaultValue(TagMode.Prefill);
            tag.Property(t => t.DefinitionChanged).HasDefaultValueSql("now()");
            tag.HasMany(t => t.Subjects).WithOne().HasForeignKey(s => s.TagId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<DocumentTagSubject>(subject =>
        {
            subject.ToTable("document_tag_subjects");
            subject.Property(s => s.Name).HasMaxLength(128);
            subject.HasIndex(s => new { s.TagId, s.Position }).IsUnique();
        });
        model.Entity<DocumentField>(field =>
        {
            field.ToTable("document_fields", table => table.HasCheckConstraint("ck_document_fields_kind",
                "kind IN ('Text', 'Date', 'WholeNumber', 'Number', 'Boolean', 'Money')"));
            field.Property(f => f.Name).HasMaxLength(128);
            field.HasIndex(f => f.Name).IsUnique();
        });
        model.Entity<DeletedDocumentSource>(source =>
        {
            source.ToTable("document_source_tombstones");
            source.Property(s => s.Source).HasMaxLength(128);
            source.Property(s => s.SourceItemId).HasMaxLength(256);
            source.HasIndex(s => new { s.Source, s.SourceItemId, s.SourcePart }).IsUnique();
        });
        model.Entity<PendingRemoval>(removal =>
        {
            removal.ToTable("pending_removals");
            removal.Property(r => r.Kind).HasMaxLength(32);
            removal.Property(r => r.Key).HasMaxLength(64);
            removal.HasIndex(r => new { r.Kind, r.Key }).IsUnique();
        });
        model.Entity<DocumentFieldValue>(field =>
        {
            field.ToTable("document_field_values", table => table.HasCheckConstraint("ck_document_field_values_kind", """
                num_nonnulls(text, date, whole_number, number, boolean) = 1 AND
                CASE kind
                    WHEN 'Text' THEN text IS NOT NULL AND currency IS NULL
                    WHEN 'Date' THEN date IS NOT NULL AND currency IS NULL
                    WHEN 'WholeNumber' THEN whole_number IS NOT NULL AND currency IS NULL
                    WHEN 'Number' THEN number IS NOT NULL AND currency IS NULL
                    WHEN 'Boolean' THEN boolean IS NOT NULL AND currency IS NULL
                    WHEN 'Money' THEN number IS NOT NULL AND currency IS NOT NULL AND currency ~ '^[A-Z]{3}$'
                    ELSE false
                END
                """));
            field.HasKey(f => new { f.DocumentId, f.FieldId });
            field.HasOne(f => f.Field).WithMany().HasForeignKey(f => new { f.FieldId, f.Kind })
                .HasPrincipalKey(f => new { f.Id, f.Kind }).OnDelete(DeleteBehavior.Restrict);
            field.Property(f => f.Currency).HasMaxLength(3);
        });
    }
}
