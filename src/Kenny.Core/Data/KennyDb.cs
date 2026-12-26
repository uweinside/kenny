using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.Core.Research;
using Kenny.Core.Settings;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;

namespace Kenny.Core.Data;

/// <summary>
/// Kenny's PostgreSQL database: jobs, documents, spending, settings and accounts. The schema changes only
/// through the migrations in <c>Data/Migrations</c>, which <see cref="DatabaseStartup"/> applies at start; no data is
/// dropped on a schema change.
/// </summary>
public sealed class KennyDb(DbContextOptions<KennyDb> options) : DbContext(options)
{
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Cost> Costs => Set<Cost>();
    public DbSet<AiTaskRun> AiTaskRuns => Set<AiTaskRun>();
    public DbSet<AiTaskCheck> AiTaskChecks => Set<AiTaskCheck>();
    public DbSet<SettingRow> Settings => Set<SettingRow>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DeletedDocumentSource> DeletedDocumentSources => Set<DeletedDocumentSource>();
    public DbSet<PendingRemoval> PendingRemovals => Set<PendingRemoval>();
    public DbSet<CorrectionRule> CorrectionRules => Set<CorrectionRule>();
    public DbSet<DocumentEmbedding> DocumentEmbeddings => Set<DocumentEmbedding>();
    public DbSet<PaperlessImportJob> PaperlessImportJobs => Set<PaperlessImportJob>();
    public DbSet<ResearchWorkspace> ResearchWorkspaces => Set<ResearchWorkspace>();
    public DbSet<MaintenanceSession> MaintenanceSessions => Set<MaintenanceSession>();

    /// <summary>The provider and conventions, shared by the host, <c>dotnet ef</c> and the tests.</summary>
    public static void Configure(DbContextOptionsBuilder builder, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.EnableSensitiveDataLogging(false)
            .UseNpgsql(connectionString, postgres => postgres.UseVector()).UseSnakeCaseNamingConvention();
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        // Enums as text keep the database readable in psql and safe when members are added.
        configurationBuilder.Properties<JobState>().HaveConversion<string>();
        configurationBuilder.Properties<ScanMode>().HaveConversion<string>();
        configurationBuilder.Properties<ScanProblem>().HaveConversion<string>();
        configurationBuilder.Properties<ProcessingStep>().HaveConversion<string>();
        configurationBuilder.Properties<ProcessingProblem>().HaveConversion<string>();
        configurationBuilder.Properties<OcrEngine>().HaveConversion<string>();
        configurationBuilder.Properties<JobSource>().HaveConversion<string>();
        configurationBuilder.Properties<Ocr.MistralOcrProblem>().HaveConversion<string>();
        configurationBuilder.Properties<CostKind>().HaveConversion<string>();
        configurationBuilder.Properties<AnalysisProblem>().HaveConversion<string>();
        configurationBuilder.Properties<AiTaskState>().HaveConversion<string>();
        configurationBuilder.Properties<DocumentAssetKind>().HaveConversion<string>();
        configurationBuilder.Properties<DocumentFieldKind>().HaveConversion<string>();
        configurationBuilder.Properties<PendingRemovalKind>().HaveConversion<string>();
        configurationBuilder.Properties<PageTextEngine>().HaveConversion<string>();
        configurationBuilder.Properties<Tags.TagMode>().HaveConversion<string>();
        configurationBuilder.Properties<Tags.TagReach>().HaveConversion<string>();
        configurationBuilder.Properties<Rules.TargetKind>().HaveConversion<string>();
        configurationBuilder.Properties<Rules.EvidenceGrade>().HaveConversion<string>();
        configurationBuilder.Properties<Rules.ValueGrade>().HaveConversion<string>();
        configurationBuilder.Properties<Rules.ReviewReason>().HaveConversion<string>();
        configurationBuilder.Properties<PaperlessImportJobState>().HaveConversion<string>();
        configurationBuilder.Properties<PaperlessImportCheckpointState>().HaveConversion<string>();
        configurationBuilder.Properties<PaperlessImportIssueOrigin>().HaveConversion<string>();
        configurationBuilder.Properties<PaperlessImportReport.IssueKind>().HaveConversion<string>();
        configurationBuilder.Properties<PaperlessImportReport.SourceKind>().HaveConversion<string>();
        configurationBuilder.Properties<CorrectionRuleTarget>().HaveConversion<string>();
        configurationBuilder.Properties<MaintenanceSuggestionKind>().HaveConversion<string>();
        configurationBuilder.Properties<MaintenanceImpact>().HaveConversion<string>();
        configurationBuilder.Properties<MaintenanceSessionState>().HaveConversion<string>();
        configurationBuilder.Properties<MaintenanceSessionItemState>().HaveConversion<string>();
        configurationBuilder.Properties<MaintenanceSessionDecision>().HaveConversion<string>();
        configurationBuilder.Properties<MaintenanceSessionChangeState>().HaveConversion<string>();
        // DateTimeOffset maps to timestamptz. Npgsql accepts only offset zero there, so every stored time comes from
        // TimeProvider.GetUtcNow (or is converted to UTC before a query).
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        DocumentModel.Configure(modelBuilder);
        DocumentSearchModel.Configure(modelBuilder);
        CorrectionReuseModel.Configure(modelBuilder);
        MaintenanceSessionModel.Configure(modelBuilder);
        PaperlessImportModel.Configure(modelBuilder);
        ResearchWorkspaceModel.Configure(modelBuilder);
        modelBuilder.Entity<Job>(job =>
        {
            job.HasKey(j => j.Id);
            job.Property(j => j.Id).HasMaxLength(32);
            job.Property(j => j.OriginalFileName).HasMaxLength(255);
            job.Property(j => j.OriginalSha256).HasMaxLength(64);
            job.HasIndex(j => j.OriginalSha256);
            // "user" is reserved in PostgreSQL; in psql, select user returns the current role instead of the column.
            job.Property(j => j.User).HasColumnName("user_name");
            job.HasIndex(j => j.State);
        });
        modelBuilder.Entity<Account>(account =>
        {
            account.HasKey(a => a.Id);
            account.Property(a => a.Username).HasMaxLength(64);
            account.Property(a => a.NormalizedUsername).HasMaxLength(64);
            account.HasIndex(a => a.NormalizedUsername).IsUnique();
            account.Property(a => a.DisplayName).HasMaxLength(100);
            account.Property(a => a.Language).HasMaxLength(10);
            account.Property(a => a.SecurityStamp).HasMaxLength(64);
        });
        modelBuilder.Entity<Cost>(cost =>
        {
            cost.HasKey(c => c.Id);
            cost.Property(c => c.JobId).HasMaxLength(32);
            cost.Property(c => c.Source).HasMaxLength(128);
            cost.Property(c => c.SourceItemId).HasMaxLength(256);
            cost.Property(c => c.Provider).HasMaxLength(64);
            cost.Property(c => c.Model).HasMaxLength(256);
            // The daily limit sums the costs since local midnight.
            cost.HasIndex(c => c.Time);
            cost.HasOne<AiTaskRun>().WithMany().HasForeignKey(c => c.TaskRunId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<AiTaskRun>(run =>
        {
            run.HasKey(r => r.Id);
            run.Property(r => r.Name).HasMaxLength(100);
            run.Property(r => r.JobId).HasMaxLength(32);
            run.Property(r => r.Source).HasMaxLength(128);
            run.Property(r => r.SourceItemId).HasMaxLength(256);
            run.Property(r => r.Provider).HasMaxLength(64);
            run.Property(r => r.Model).HasMaxLength(256);
            run.Property(r => r.CheckVersion).HasMaxLength(32);
            run.Property(r => r.Outcome).HasMaxLength(64);
            run.HasIndex(r => r.JobId);
            run.HasIndex(r => r.DocumentId);
            run.HasIndex(r => r.Started);
            run.HasMany(r => r.Checks).WithOne().HasForeignKey(c => c.TaskRunId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiTaskCheck>(check =>
        {
            check.HasKey(c => c.Id);
            check.Property(c => c.Check).HasMaxLength(64);
            check.Property(c => c.Target).HasMaxLength(256);
            check.Property(c => c.Decision).HasMaxLength(64);
            check.Property(c => c.Reason).HasMaxLength(64);
            check.ToTable("ai_task_checks");
        });
        modelBuilder.Entity<SettingRow>(row =>
        {
            row.HasKey(r => r.Key);
            row.Property(r => r.Key).HasMaxLength(64);
            row.Property(r => r.Json).HasColumnType("jsonb");
        });
    }
}
