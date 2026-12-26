using Kenny.Core.Access;
using Kenny.Core.Paperless;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Data;

internal static class PaperlessImportModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<PaperlessImportJob>(job =>
        {
            job.ToTable("paperless_import_jobs");
            job.HasKey(j => j.Id);
            job.Property(j => j.SourceNamespace).HasMaxLength(128);
            job.Property(j => j.PlanSha256).HasMaxLength(64);
            job.HasIndex(j => j.SourceNamespace).IsUnique();
            job.HasOne<Account>().WithMany().HasForeignKey(j => j.OwnerId).OnDelete(DeleteBehavior.Restrict);
            job.HasMany(j => j.Checkpoints).WithOne().HasForeignKey(c => c.JobId).OnDelete(DeleteBehavior.Cascade);
            job.HasMany(j => j.Issues).WithOne().HasForeignKey(i => i.JobId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<PaperlessImportCheckpoint>(checkpoint =>
        {
            checkpoint.ToTable("paperless_import_checkpoints", table => table.HasCheckConstraint(
                "ck_paperless_import_checkpoints_source", "btrim(source_item_id) <> '' AND source_part > 0"));
            checkpoint.HasKey(c => new { c.JobId, c.SourceItemId, c.SourcePart });
            checkpoint.Property(c => c.SourceItemId).HasMaxLength(256);
            checkpoint.Property(c => c.ExpectedSha256).HasMaxLength(64);
            checkpoint.Property(c => c.Problem).HasMaxLength(64);
            checkpoint.HasIndex(c => new { c.JobId, c.State });
        });
        model.Entity<PaperlessImportIssueRow>(issue =>
        {
            issue.ToTable("paperless_import_issues");
            issue.HasKey(i => i.Id);
            issue.Property(i => i.Field).HasMaxLength(64);
            issue.Property(i => i.Reason).HasMaxLength(96);
            issue.HasIndex(i => new { i.JobId, i.Origin, i.Source, i.SourceId, i.Field, i.Reason });
        });
    }
}
