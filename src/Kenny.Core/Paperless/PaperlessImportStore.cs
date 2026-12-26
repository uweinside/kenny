using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Paperless;

internal sealed class PaperlessImportStore(IDbContextFactory<KennyDb> databases, TimeProvider time)
{
    public async Task<Guid> PrepareAsync(
        int ownerId, string sourceNamespace, PaperlessImportPlan plan, PaperlessImportMode mode, string fingerprint,
        CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var existing = await db.PaperlessImportJobs.Include(j => j.Checkpoints)
            .SingleOrDefaultAsync(j => j.SourceNamespace == sourceNamespace, cancellationToken);
        if (existing is not null)
        {
            if (existing.PlanSha256 != fingerprint)
                throw new InvalidOperationException("The import source no longer matches its prepared job.");
            if (existing.Mode != mode)
                throw new InvalidOperationException("The prepared import uses a different policy.");
            if (existing.OwnerId != ownerId)
                throw new InvalidOperationException("The prepared import belongs to a different Kenny account.");
            return existing.Id;
        }

        if (plan.Documents.Any(entry => entry.Source.Namespace != sourceNamespace))
            throw new InvalidOperationException("The import plan contains a different source namespace.");
        if (!await db.Accounts.AnyAsync(a => a.Id == ownerId && !a.Disabled, cancellationToken))
            throw new ArgumentException("The import owner must be a current, enabled Kenny account.", nameof(ownerId));
        var source = plan.Report.Inventory.SingleOrDefault(count => count.Kind == PaperlessImportReport.SourceKind.Document);
        var job = new PaperlessImportJob
        {
            OwnerId = ownerId,
            SourceNamespace = sourceNamespace,
            PlanSha256 = fingerprint,
            Mode = mode,
            State = PaperlessImportJobState.Prepared,
            ExpectedSourceRows = source?.SourceRows ?? 0,
            ExpectedDocuments = plan.Documents.Count,
            ExpectedOriginalReferences = plan.Report.ExpectedOriginalReferences,
            ExpectedDistinctOriginals = plan.Report.ExpectedDistinctOriginals,
            ExpectedTagAssignments = plan.Report.ExpectedTagAssignments,
            ExpectedFieldValues = plan.Report.ExpectedFieldValues,
            ExpectedRelationshipReferences = plan.Report.ExpectedRelationshipReferences,
            Created = now,
            Updated = now,
        };
        foreach (var entry in plan.Documents)
        {
            job.Checkpoints.Add(new PaperlessImportCheckpoint
            {
                SourceItemId = entry.Source.ItemId,
                SourcePart = entry.Source.Part,
                ExpectedSha256 = entry.OriginalSha256 ?? "",
            });
        }
        foreach (var issue in plan.Report.Issues)
            job.Issues.Add(Map(issue, PaperlessImportIssueOrigin.DryRun));
        db.PaperlessImportJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        return job.Id;
    }

    public async Task<PaperlessImportJob?> GetAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await db.PaperlessImportJobs.AsNoTracking()
            .SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
    }

    public Task<PaperlessImportJob?> GetAsync(
        int ownerId, string sourceNamespace, CancellationToken cancellationToken) =>
        GetSourceAsync(ownerId, sourceNamespace, cancellationToken);

    async Task<PaperlessImportJob?> GetSourceAsync(
        int ownerId, string sourceNamespace, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await db.PaperlessImportJobs.AsNoTracking()
            .SingleOrDefaultAsync(j => j.OwnerId == ownerId && j.SourceNamespace == sourceNamespace, cancellationToken);
    }

    public async Task SetStateAsync(Guid jobId, PaperlessImportJobState state, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var job = await db.PaperlessImportJobs.SingleAsync(j => j.Id == jobId, cancellationToken);
        job.State = state;
        job.Updated = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task PauseForAsync(
        Guid jobId, string itemId, int part, string problem, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var job = await db.PaperlessImportJobs.SingleAsync(j => j.Id == jobId, cancellationToken);
        job.State = PaperlessImportJobState.Paused;
        job.Updated = time.GetUtcNow();
        var checkpoint = await db.Set<PaperlessImportCheckpoint>()
            .SingleAsync(c => c.JobId == jobId && c.SourceItemId == itemId && c.SourcePart == part, cancellationToken);
        checkpoint.Problem = problem;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<PaperlessImportCheckpoint?> NextAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await db.Set<PaperlessImportCheckpoint>().AsNoTracking()
            .Where(c => c.JobId == jobId && c.State == PaperlessImportCheckpointState.Pending)
            .OrderBy(c => c.SourceItemId).ThenBy(c => c.SourcePart).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task AttemptAsync(Guid jobId, string itemId, int part, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var checkpoint = await db.Set<PaperlessImportCheckpoint>()
            .SingleAsync(c => c.JobId == jobId && c.SourceItemId == itemId && c.SourcePart == part, cancellationToken);
        checkpoint.Attempts++;
        checkpoint.Problem = null;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task FileAsync(Guid jobId, string itemId, int part, Guid documentId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var checkpoint = await db.Set<PaperlessImportCheckpoint>()
            .SingleAsync(c => c.JobId == jobId && c.SourceItemId == itemId && c.SourcePart == part, cancellationToken);
        checkpoint.State = PaperlessImportCheckpointState.Filed;
        checkpoint.DocumentId = documentId;
        checkpoint.Completed = time.GetUtcNow();
        checkpoint.Problem = null;
        var otherPending = await db.Set<PaperlessImportCheckpoint>().AnyAsync(c => c.JobId == jobId
            && (c.SourceItemId != itemId || c.SourcePart != part)
            && c.State != PaperlessImportCheckpointState.Filed
            && c.State != PaperlessImportCheckpointState.PermanentlyDeleted,
            cancellationToken);
        if (!otherPending)
        {
            var job = await db.PaperlessImportJobs.SingleAsync(j => j.Id == jobId, cancellationToken);
            job.State = PaperlessImportJobState.Completed;
            job.Updated = time.GetUtcNow();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task PermanentlyDeletedAsync(
        Guid jobId, string itemId, int part, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var checkpoint = await db.Set<PaperlessImportCheckpoint>()
            .SingleAsync(c => c.JobId == jobId && c.SourceItemId == itemId && c.SourcePart == part, cancellationToken);
        checkpoint.State = PaperlessImportCheckpointState.PermanentlyDeleted;
        checkpoint.DocumentId = null;
        checkpoint.Completed = time.GetUtcNow();
        checkpoint.Problem = null;
        if (!await db.Set<PaperlessImportCheckpoint>().AnyAsync(c => c.JobId == jobId
            && (c.SourceItemId != itemId || c.SourcePart != part)
            && c.State != PaperlessImportCheckpointState.Filed
            && c.State != PaperlessImportCheckpointState.PermanentlyDeleted,
            cancellationToken))
        {
            var job = await db.PaperlessImportJobs.SingleAsync(j => j.Id == jobId, cancellationToken);
            job.State = PaperlessImportJobState.Completed;
            job.Updated = time.GetUtcNow();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task FailAsync(Guid jobId, string? itemId, int? part, string problem, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var job = await db.PaperlessImportJobs.SingleAsync(j => j.Id == jobId, cancellationToken);
        job.State = PaperlessImportJobState.Failed;
        job.Updated = time.GetUtcNow();
        if (itemId is not null && part is { } sourcePart)
        {
            var checkpoint = await db.Set<PaperlessImportCheckpoint>()
                .SingleAsync(c => c.JobId == jobId && c.SourceItemId == itemId && c.SourcePart == sourcePart, cancellationToken);
            checkpoint.State = PaperlessImportCheckpointState.Failed;
            checkpoint.Problem = problem;
        }
        if (!await db.Set<PaperlessImportIssueRow>().AnyAsync(i =>
            i.JobId == jobId && i.Origin == PaperlessImportIssueOrigin.Execution
            && i.Source == PaperlessImportReport.SourceKind.Document
            && i.SourceId == ParseId(itemId) && i.Field == "import" && i.Reason == problem, cancellationToken))
        {
            db.Set<PaperlessImportIssueRow>().Add(Map(
                new(PaperlessImportReport.IssueKind.Discrepancy, PaperlessImportReport.SourceKind.Document,
                    ParseId(itemId), "import", problem), PaperlessImportIssueOrigin.Execution, jobId));
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RetryAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var job = await db.PaperlessImportJobs.Include(j => j.Checkpoints).Include(j => j.Issues)
            .SingleAsync(j => j.Id == jobId, cancellationToken);
        foreach (var checkpoint in job.Checkpoints.Where(c => c.State == PaperlessImportCheckpointState.Failed))
        {
            checkpoint.State = PaperlessImportCheckpointState.Pending;
            checkpoint.Problem = null;
        }
        foreach (var issue in job.Issues.Where(i => i.Origin == PaperlessImportIssueOrigin.Execution).ToArray())
            db.Remove(issue);
        job.State = PaperlessImportJobState.Running;
        job.Updated = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task CompleteAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        await CompleteAsync(db, jobId, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<PaperlessImportResult> ResultAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var job = await db.PaperlessImportJobs.AsNoTracking()
            .Include(j => j.Checkpoints).Include(j => j.Issues)
            .SingleAsync(j => j.Id == jobId, cancellationToken);
        var filedIds = job.Checkpoints.Where(c => c.State == PaperlessImportCheckpointState.Filed && c.DocumentId.HasValue)
            .Select(c => c.DocumentId!.Value).ToArray();
        var documents = await db.Documents.AsNoTracking()
            .Where(d => filedIds.Contains(d.Id))
            .Include(d => d.Assets)
            .Include(d => d.Tags)
            .Include(d => d.Fields)
            .ToListAsync(cancellationToken);
        var blocking = job.Issues.Any(IsBlocking);
        var reconciled = job.State == PaperlessImportJobState.Completed && !blocking
            && documents.Count == job.ExpectedDocuments
            && job.Checkpoints.All(c => c.State is PaperlessImportCheckpointState.Filed
                or PaperlessImportCheckpointState.PermanentlyDeleted);
        return new(
            job.Id,
            job.Mode,
            job.State,
            job.ExpectedSourceRows,
            job.ExpectedDocuments,
            documents.Count,
            job.Checkpoints.Count(c => c.State == PaperlessImportCheckpointState.Failed),
            job.Checkpoints.Count(c => c.State == PaperlessImportCheckpointState.Pending),
            job.Checkpoints.Count(c => c.State == PaperlessImportCheckpointState.PermanentlyDeleted),
            job.ExpectedOriginalReferences,
            reconciled ? documents.Sum(d => d.Assets.Count(a => a.Kind == Documents.DocumentAssetKind.Original)) : 0,
            job.ExpectedDistinctOriginals,
            reconciled ? documents.SelectMany(d => d.Assets)
                .Where(a => a.Kind == Documents.DocumentAssetKind.Original).Select(a => a.Sha256).Distinct().Count() : 0,
            job.ExpectedTagAssignments,
            documents.Sum(d => d.Tags.Count),
            job.ExpectedFieldValues,
            documents.Sum(d => d.Fields.Count),
            job.ExpectedRelationshipReferences,
            reconciled ? job.ExpectedRelationshipReferences : 0,
            job.Issues.Count(i => i.Origin == PaperlessImportIssueOrigin.DryRun && IsBlocking(i)),
            job.Issues.Count(i => i.Origin == PaperlessImportIssueOrigin.Execution),
            job.Checkpoints.OrderBy(c => c.SourceItemId).ThenBy(c => c.SourcePart)
                .Select(c => new PaperlessImportCheckpointResult(
                    c.SourceItemId, c.SourcePart, c.State, c.Attempts, c.DocumentId, c.Problem)).ToArray());
    }

    static async Task CompleteAsync(KennyDb db, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var job = await db.PaperlessImportJobs.Include(j => j.Checkpoints)
            .SingleAsync(j => j.Id == jobId, cancellationToken);
        if (job.Checkpoints.All(c => c.State is PaperlessImportCheckpointState.Filed
            or PaperlessImportCheckpointState.PermanentlyDeleted))
        {
            job.State = PaperlessImportJobState.Completed;
            job.Updated = now;
        }
    }

    static bool IsBlocking(PaperlessImportIssueRow issue) => issue.Kind is
        PaperlessImportReport.IssueKind.Discrepancy or PaperlessImportReport.IssueKind.UnresolvedLink;

    static PaperlessImportIssueRow Map(PaperlessImportReport.Issue issue, PaperlessImportIssueOrigin origin,
        Guid jobId = default) => new()
        {
            JobId = jobId,
            Origin = origin,
            Kind = issue.Kind,
            Source = issue.Source,
            SourceId = issue.Id,
            Field = issue.Field,
            Reason = issue.Reason,
            RelatedId = issue.RelatedId,
            FieldId = issue.FieldId,
        };

    static int ParseId(string? id) =>
        int.TryParse(id, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
}
