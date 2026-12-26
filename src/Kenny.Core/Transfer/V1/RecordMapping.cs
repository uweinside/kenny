using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.Core.Research;
using Pgvector;

namespace Kenny.Core.Transfer.V1;

/// <summary>
/// Maps between Kenny's tables and the version 1 records, both directions side by side. A change to persistent data
/// needs a decision here: export it, or list it as excluded in <c>ExportCoverageTests</c>.
/// </summary>
internal static class RecordMapping
{
    public static AccountRecord ToRecord(Account account) => new()
    {
        Id = account.Id,
        Username = account.Username,
        DisplayName = account.DisplayName,
        Language = account.Language,
        IsAdmin = account.IsAdmin,
        Disabled = account.Disabled,
        Created = account.Created,
        Changed = account.Changed,
        LastSignIn = account.LastSignIn,
        LastScanner = account.LastScanner,
        LastPreset = account.LastPreset,
    };

    public static TagRecord ToRecord(DocumentTag tag) => new()
    {
        Id = tag.Id,
        Name = tag.Name,
        Rule = tag.Rule,
        Exclusion = tag.Exclusion,
        Reach = tag.Reach,
        Mode = tag.Mode,
        DefinitionChanged = tag.DefinitionChanged,
        Subjects = [.. tag.Subjects.OrderBy(s => s.Position).Select(s => new TagSubjectRecord { Name = s.Name, Terms = s.Terms })],
    };

    public static DocumentTag ToEntity(TagRecord record, Func<int> nextSubject)
    {
        var tag = new DocumentTag
        {
            Id = record.Id,
            Name = record.Name,
            Rule = record.Rule,
            Exclusion = record.Exclusion,
            Reach = record.Reach,
            Mode = record.Mode,
            DefinitionChanged = record.DefinitionChanged.ToUniversalTime(),
        };
        for (var i = 0; i < record.Subjects.Count; i++)
            tag.Subjects.Add(new DocumentTagSubject { Id = nextSubject(), Position = i, Name = record.Subjects[i].Name, Terms = [.. record.Subjects[i].Terms] });
        return tag;
    }

    /// <param name="job">The row as the snapshot saw it.</param>
    /// <param name="originalFile">The archive path of the uploaded original, if there is one.</param>
    public static JobRecord ToRecord(Job job, string? originalFile) => new()
    {
        Id = job.Id,
        User = job.User,
        Scanner = job.Scanner,
        Preset = job.Preset,
        Source = job.Source,
        Mode = job.Mode,
        State = job.State,
        Scanning = job.Scanning,
        ScanProblem = job.ScanProblem,
        Pages = job.Pages,
        Step = job.Step,
        ProcessingProblem = job.ProcessingProblem,
        BlankPages = job.BlankPages,
        TextSource = job.TextSource,
        OriginalFileName = job.OriginalFileName,
        OriginalFile = originalFile,
        ExactDuplicate = job.ExactDuplicate,
        MistralProblem = job.MistralProblem,
        TesseractCharacters = job.TesseractCharacters,
        TesseractMs = job.TesseractMs,
        MistralCharacters = job.MistralCharacters,
        MistralPages = job.MistralPages,
        MistralMs = job.MistralMs,
        AnalysisProblem = job.AnalysisProblem,
        TagProblem = job.TagProblem,
        PromptVersion = job.PromptVersion,
        ChatPromptTokens = job.ChatPromptTokens,
        ChatCompletionTokens = job.ChatCompletionTokens,
        ChatMs = job.ChatMs,
        ReviewedBy = job.ReviewedBy,
        Reviewed = job.Reviewed,
        DocumentId = job.DocumentId,
        CostMicroUsd = job.CostMicroUsd,
        Created = job.Created,
        Updated = job.Updated,
    };

    /// <summary>
    /// A job that was scanning or processing during the export comes back stopped, with its captured pages: the restore
    /// must not start a scan, OCR or a paid request by itself. The person continues it from the inbox.
    /// </summary>
    public static Job ToEntity(JobRecord record, string? originalSha256)
    {
        var interrupted = record.State == JobState.Processing;
        return new Job
        {
            Id = record.Id,
            User = record.User,
            Scanner = record.Scanner,
            Preset = record.Preset,
            Source = record.Source,
            Mode = record.Mode,
            State = interrupted ? JobState.Failed : record.State,
            Scanning = false,
            ScanProblem = record.Scanning ? Escl.ScanProblem.Interrupted : record.ScanProblem,
            Pages = record.Pages,
            Step = interrupted ? null : record.Step,
            ProcessingProblem = interrupted ? ProcessingProblem.Interrupted : record.ProcessingProblem,
            BlankPages = record.BlankPages,
            TextSource = record.TextSource,
            OriginalFileName = record.OriginalFileName,
            OriginalSha256 = originalSha256,
            ExactDuplicate = record.ExactDuplicate,
            MistralProblem = record.MistralProblem,
            TesseractCharacters = record.TesseractCharacters,
            TesseractMs = record.TesseractMs,
            MistralCharacters = record.MistralCharacters,
            MistralPages = record.MistralPages,
            MistralMs = record.MistralMs,
            AnalysisProblem = record.AnalysisProblem,
            TagProblem = record.TagProblem,
            PromptVersion = record.PromptVersion,
            ChatPromptTokens = record.ChatPromptTokens,
            ChatCompletionTokens = record.ChatCompletionTokens,
            ChatMs = record.ChatMs,
            ReviewedBy = record.ReviewedBy,
            Reviewed = record.Reviewed?.ToUniversalTime(),
            DocumentId = record.DocumentId,
            CostMicroUsd = record.CostMicroUsd,
            Created = record.Created.ToUniversalTime(),
            Updated = record.Updated.ToUniversalTime(),
        };
    }

    public static DocumentRecord ToRecord(Document document, Func<DocumentAsset, string> file) => new()
    {
        Id = document.Id,
        OwnerId = document.OwnerId,
        Revision = document.Revision,
        HouseholdVisible = document.HouseholdVisible,
        Source = document.Source,
        SourceItemId = document.SourceItemId,
        SourcePart = document.SourcePart,
        FiledAt = document.FiledAt,
        ReviewedBy = document.ReviewedBy,
        ReviewedAt = document.ReviewedAt,
        TrashedAt = document.TrashedAt,
        Title = document.Title,
        Summary = document.Summary,
        DocumentDate = document.DocumentDate,
        CorrespondentId = document.CorrespondentId,
        TypeId = document.TypeId,
        TagIds = [.. document.Tags.Select(t => t.Id).Order()],
        Fields = [.. document.Fields.OrderBy(f => f.FieldId).Select(f => new FieldValueRecord
        {
            FieldId = f.FieldId,
            Kind = f.Kind,
            Text = f.Text,
            Date = f.Date,
            WholeNumber = f.WholeNumber,
            Number = f.Number,
            Boolean = f.Boolean,
            Currency = f.Currency,
        })],
        Pages = [.. document.Pages.OrderBy(p => p.Number).Select(p => new PageRecord { Id = p.Id, Number = p.Number, SourceNumber = p.SourceNumber })],
        Assets = [.. document.Assets.OrderBy(a => a.Kind).ThenBy(a => a.Id).Select(a => new AssetRecord
        {
            Id = a.Id,
            Kind = a.Kind,
            File = file(a),
            MediaType = a.MediaType,
            Pages = [.. a.Pages.OrderBy(p => p.Number).Select(p => new AssetPageRecord { PageId = p.PageId, Number = p.Number })],
        })],
        JobIds = [.. document.Jobs.Select(j => j.JobId).Order(StringComparer.Ordinal)],
        ReviewEvidence = [.. document.ReviewEvidence.OrderBy(e => e.Id).Select(e => new ReviewEvidenceRecord
        {
            Target = e.Target,
            TargetName = e.TargetName,
            Value = e.Value,
            Quote = e.Quote,
            EvidenceGrade = e.EvidenceGrade,
            Grade = e.Grade,
            Reason = e.Reason,
        })],
        Corrections = [.. document.Corrections.OrderBy(c => c.Revision).Select(c => new CorrectionRecord
        {
            Id = c.Id,
            Revision = c.Revision,
            ReviewedById = c.ReviewedById,
            ReviewedBy = c.ReviewedBy,
            ReviewedAt = c.ReviewedAt,
            Before = ToRecord(DocumentMetadataSnapshot.FromJson(c.BeforeJson)),
            After = ToRecord(DocumentMetadataSnapshot.FromJson(c.AfterJson)),
        })],
        SourceMetadata = Json(document.SourceMetadataJson),
    };

    /// <param name="record">The document; its references have been checked.</param>
    /// <param name="accounts">Archive account IDs to the accounts here.</param>
    /// <param name="tags">The tags already restored.</param>
    /// <param name="fields">The fields already restored.</param>
    /// <param name="sha256">The digest behind an asset's archive path.</param>
    /// <param name="nextEvidence">Numbers the review evidence.</param>
    public static Document ToEntity(DocumentRecord record, IReadOnlyDictionary<int, int> accounts,
        IReadOnlyDictionary<int, DocumentTag> tags, IReadOnlyDictionary<int, DocumentField> fields, Func<AssetRecord, string> sha256, Func<int> nextEvidence)
    {
        var document = new Document
        {
            Id = record.Id,
            OwnerId = accounts[record.OwnerId],
            Revision = record.Revision,
            HouseholdVisible = record.HouseholdVisible,
            Source = record.Source,
            SourceItemId = record.SourceItemId,
            SourcePart = record.SourcePart,
            FiledAt = record.FiledAt?.ToUniversalTime(),
            ReviewedBy = record.ReviewedBy,
            ReviewedAt = record.ReviewedAt?.ToUniversalTime(),
            TrashedAt = record.TrashedAt?.ToUniversalTime(),
            Title = record.Title,
            Summary = record.Summary,
            DocumentDate = record.DocumentDate,
            CorrespondentId = record.CorrespondentId,
            TypeId = record.TypeId,
            SourceMetadataJson = record.SourceMetadata?.GetRawText(),
        };
        foreach (var id in record.TagIds)
            document.Tags.Add(tags[id]);
        foreach (var value in record.Fields)
            document.Fields.Add(new DocumentFieldValue
            {
                DocumentId = record.Id,
                FieldId = value.FieldId,
                Field = fields[value.FieldId],
                Kind = value.Kind,
                Text = value.Text,
                Date = value.Date,
                WholeNumber = value.WholeNumber,
                Number = value.Number,
                Boolean = value.Boolean,
                Currency = value.Currency,
            });
        foreach (var page in record.Pages)
            document.Pages.Add(new DocumentPage { Id = page.Id, DocumentId = record.Id, Number = page.Number, SourceNumber = page.SourceNumber });
        foreach (var item in record.Assets)
        {
            var asset = new DocumentAsset { Id = item.Id, DocumentId = record.Id, Kind = item.Kind, Sha256 = sha256(item), MediaType = item.MediaType };
            foreach (var page in item.Pages)
                asset.Pages.Add(new DocumentAssetPage { DocumentId = record.Id, AssetId = item.Id, PageId = page.PageId, Number = page.Number });
            document.Assets.Add(asset);
        }
        foreach (var jobId in record.JobIds)
            document.Jobs.Add(new DocumentJob { DocumentId = record.Id, JobId = jobId });
        foreach (var evidence in record.ReviewEvidence)
            document.ReviewEvidence.Add(new DocumentReviewEvidence
            {
                Id = nextEvidence(),
                DocumentId = record.Id,
                Target = evidence.Target,
                TargetName = evidence.TargetName,
                Value = evidence.Value,
                Quote = evidence.Quote,
                EvidenceGrade = evidence.EvidenceGrade,
                Grade = evidence.Grade,
                Reason = evidence.Reason,
            });
        foreach (var correction in record.Corrections)
            document.Corrections.Add(new DocumentCorrection
            {
                Id = correction.Id,
                DocumentId = record.Id,
                Revision = correction.Revision,
                ReviewedById = accounts[correction.ReviewedById],
                ReviewedBy = correction.ReviewedBy,
                ReviewedAt = correction.ReviewedAt.ToUniversalTime(),
                BeforeJson = ToSnapshot(correction.Before).ToJson(),
                AfterJson = ToSnapshot(correction.After).ToJson(),
            });
        return document;
    }

    static MetadataRecord ToRecord(DocumentMetadataSnapshot snapshot) => new()
    {
        Title = snapshot.Title,
        Summary = snapshot.Summary,
        DocumentDate = snapshot.DocumentDate,
        Correspondent = snapshot.Correspondent,
        Type = snapshot.Type,
        Tags = snapshot.Tags,
        Fields = [.. snapshot.Fields.Select(f => new MetadataFieldRecord { Id = f.Id, Name = f.Name, Kind = f.Kind, Value = f.Value })],
    };

    static DocumentMetadataSnapshot ToSnapshot(MetadataRecord record) => new(
        record.Title, record.Summary, record.DocumentDate, record.Correspondent, record.Type, record.Tags,
        [.. record.Fields.Select(f => new DocumentMetadataSnapshot.Field(f.Id, f.Name, f.Kind, f.Value))]);

    public static EmbeddingRecord ToRecord(DocumentEmbedding embedding) => new()
    {
        DocumentId = embedding.DocumentId,
        PageId = embedding.PageId,
        Engine = embedding.Engine,
        SourceId = embedding.SourceId,
        Model = embedding.Model,
        DocumentRevision = embedding.DocumentRevision,
        IndexedAt = embedding.IndexedAt,
        Vector = Bytes(embedding.Vector.Memory.Span),
    };

    public static DocumentEmbedding ToEntity(EmbeddingRecord record, long id) => new()
    {
        Id = id,
        DocumentId = record.DocumentId,
        PageId = record.PageId,
        Engine = record.Engine,
        SourceId = record.SourceId,
        Model = record.Model,
        DocumentRevision = record.DocumentRevision,
        IndexedAt = record.IndexedAt.ToUniversalTime(),
        Vector = new Vector(Floats(record.Vector)),
    };

    static byte[] Bytes(ReadOnlySpan<float> values)
    {
        var bytes = new byte[values.Length * sizeof(float)];
        for (var i = 0; i < values.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), values[i]);
        return bytes;
    }

    static float[] Floats(ReadOnlySpan<byte> bytes)
    {
        var values = new float[bytes.Length / sizeof(float)];
        for (var i = 0; i < values.Length; i++)
            values[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]);
        return values;
    }

    public static DeletedSourceRecord ToRecord(DeletedDocumentSource source) => new()
    {
        Id = source.Id,
        Source = source.Source,
        SourceItemId = source.SourceItemId,
        SourcePart = source.SourcePart,
        DeletedAt = source.DeletedAt,
    };

    public static DeletedDocumentSource ToEntity(DeletedSourceRecord record) => new()
    {
        Id = record.Id,
        Source = record.Source,
        SourceItemId = record.SourceItemId,
        SourcePart = record.SourcePart,
        DeletedAt = record.DeletedAt.ToUniversalTime(),
    };

    public static CorrectionRuleRecord ToRecord(CorrectionRule rule) => new()
    {
        Id = rule.Id,
        OwnerId = rule.OwnerId,
        HouseholdVisible = rule.HouseholdVisible,
        Target = rule.Target,
        TargetName = rule.TargetName,
        Match = rule.Match,
        Replacement = rule.Replacement,
        Reason = rule.Reason,
        CreatedAt = rule.CreatedAt,
    };

    public static CorrectionRule ToEntity(CorrectionRuleRecord record, IReadOnlyDictionary<int, int> accounts) => new()
    {
        Id = record.Id,
        OwnerId = accounts[record.OwnerId],
        HouseholdVisible = record.HouseholdVisible,
        Target = record.Target,
        TargetName = record.TargetName,
        Match = record.Match,
        Replacement = record.Replacement,
        Reason = record.Reason,
        CreatedAt = record.CreatedAt.ToUniversalTime(),
    };

    public static PaperlessImportRecord ToRecord(PaperlessImportJob import) => new()
    {
        Id = import.Id,
        OwnerId = import.OwnerId,
        SourceNamespace = import.SourceNamespace,
        PlanSha256 = import.PlanSha256,
        Mode = import.Mode,
        State = import.State,
        ExpectedSourceRows = import.ExpectedSourceRows,
        ExpectedDocuments = import.ExpectedDocuments,
        ExpectedOriginalReferences = import.ExpectedOriginalReferences,
        ExpectedDistinctOriginals = import.ExpectedDistinctOriginals,
        ExpectedTagAssignments = import.ExpectedTagAssignments,
        ExpectedFieldValues = import.ExpectedFieldValues,
        ExpectedRelationshipReferences = import.ExpectedRelationshipReferences,
        Created = import.Created,
        Updated = import.Updated,
    };

    /// <summary>An import that was running comes back paused; an administrator resumes it.</summary>
    public static PaperlessImportJob ToEntity(PaperlessImportRecord record, IReadOnlyDictionary<int, int> accounts) => new()
    {
        Id = record.Id,
        OwnerId = accounts[record.OwnerId],
        SourceNamespace = record.SourceNamespace,
        PlanSha256 = record.PlanSha256,
        Mode = record.Mode,
        State = record.State == PaperlessImportJobState.Running ? PaperlessImportJobState.Paused : record.State,
        ExpectedSourceRows = record.ExpectedSourceRows,
        ExpectedDocuments = record.ExpectedDocuments,
        ExpectedOriginalReferences = record.ExpectedOriginalReferences,
        ExpectedDistinctOriginals = record.ExpectedDistinctOriginals,
        ExpectedTagAssignments = record.ExpectedTagAssignments,
        ExpectedFieldValues = record.ExpectedFieldValues,
        ExpectedRelationshipReferences = record.ExpectedRelationshipReferences,
        Created = record.Created.ToUniversalTime(),
        Updated = record.Updated.ToUniversalTime(),
    };

    public static PaperlessImportItemRecord ToRecord(PaperlessImportCheckpoint item) => new()
    {
        ImportId = item.JobId,
        SourceItemId = item.SourceItemId,
        SourcePart = item.SourcePart,
        ExpectedSha256 = item.ExpectedSha256,
        State = item.State,
        Attempts = item.Attempts,
        DocumentId = item.DocumentId,
        Problem = item.Problem,
        Completed = item.Completed,
    };

    public static PaperlessImportCheckpoint ToEntity(PaperlessImportItemRecord record) => new()
    {
        JobId = record.ImportId,
        SourceItemId = record.SourceItemId,
        SourcePart = record.SourcePart,
        ExpectedSha256 = record.ExpectedSha256,
        State = record.State,
        Attempts = record.Attempts,
        DocumentId = record.DocumentId,
        Problem = record.Problem,
        Completed = record.Completed?.ToUniversalTime(),
    };

    public static PaperlessImportIssueRecord ToRecord(PaperlessImportIssueRow issue) => new()
    {
        ImportId = issue.JobId,
        Origin = issue.Origin,
        Kind = issue.Kind,
        Source = issue.Source,
        SourceId = issue.SourceId,
        Field = issue.Field,
        Reason = issue.Reason,
        RelatedId = issue.RelatedId,
        FieldId = issue.FieldId,
    };

    public static PaperlessImportIssueRow ToEntity(PaperlessImportIssueRecord record, long id) => new()
    {
        Id = id,
        JobId = record.ImportId,
        Origin = record.Origin,
        Kind = record.Kind,
        Source = record.Source,
        SourceId = record.SourceId,
        Field = record.Field,
        Reason = record.Reason,
        RelatedId = record.RelatedId,
        FieldId = record.FieldId,
    };

    public static AiTaskRecord ToRecord(AiTaskRun run) => new()
    {
        Id = run.Id,
        Name = run.Name,
        JobId = run.JobId,
        DocumentId = run.DocumentId,
        Source = run.Source,
        SourceItemId = run.SourceItemId,
        SourcePart = run.SourcePart,
        Provider = run.Provider,
        Model = run.Model,
        PromptVersion = run.PromptVersion,
        CheckVersion = run.CheckVersion,
        State = run.State,
        Outcome = run.Outcome,
        Requests = run.Requests,
        PromptTokens = run.PromptTokens,
        CompletionTokens = run.CompletionTokens,
        MicroUsd = run.MicroUsd,
        Started = run.Started,
        Completed = run.Completed,
        Checks = [.. run.Checks.OrderBy(c => c.Id).Select(c => new AiTaskCheckRecord { Check = c.Check, Target = c.Target, Decision = c.Decision, Reason = c.Reason })],
    };

    /// <summary>A task that was running has no result here, so it comes back cancelled.</summary>
    public static AiTaskRun ToEntity(AiTaskRecord record, Func<long> nextCheck)
    {
        var run = new AiTaskRun
        {
            Id = record.Id,
            Name = record.Name,
            JobId = record.JobId,
            DocumentId = record.DocumentId,
            Source = record.Source,
            SourceItemId = record.SourceItemId,
            SourcePart = record.SourcePart,
            Provider = record.Provider,
            Model = record.Model,
            PromptVersion = record.PromptVersion,
            CheckVersion = record.CheckVersion,
            State = record.State == AiTaskState.Running ? AiTaskState.Cancelled : record.State,
            Outcome = record.Outcome,
            Requests = record.Requests,
            PromptTokens = record.PromptTokens,
            CompletionTokens = record.CompletionTokens,
            MicroUsd = record.MicroUsd,
            Started = record.Started.ToUniversalTime(),
            Completed = record.Completed?.ToUniversalTime(),
        };
        foreach (var check in record.Checks)
            run.Checks.Add(new AiTaskCheck { Id = nextCheck(), TaskRunId = record.Id, Check = check.Check, Target = check.Target, Decision = check.Decision, Reason = check.Reason });
        return run;
    }

    public static CostRecord ToRecord(Cost cost) => new()
    {
        JobId = cost.JobId,
        DocumentId = cost.DocumentId,
        Source = cost.Source,
        SourceItemId = cost.SourceItemId,
        SourcePart = cost.SourcePart,
        TaskId = cost.TaskRunId,
        Provider = cost.Provider,
        Model = cost.Model,
        Kind = cost.Kind,
        Time = cost.Time,
        Reserved = cost.Reserved,
        Units = cost.Units,
        MicroUsd = cost.MicroUsd,
    };

    public static Cost ToEntity(CostRecord record, long id) => new()
    {
        Id = id,
        JobId = record.JobId,
        DocumentId = record.DocumentId,
        Source = record.Source,
        SourceItemId = record.SourceItemId,
        SourcePart = record.SourcePart,
        TaskRunId = record.TaskId,
        Provider = record.Provider,
        Model = record.Model,
        Kind = record.Kind,
        Time = record.Time.ToUniversalTime(),
        Reserved = record.Reserved,
        Units = record.Units,
        MicroUsd = record.MicroUsd,
    };

    public static ResearchWorkspaceRecord ToRecord(ResearchWorkspace workspace) => new()
    {
        AccountId = workspace.AccountId,
        Changed = workspace.Changed,
        State = Json(workspace.StateJson)!.Value, // The column is required.
    };

    public static ResearchWorkspace ToEntity(ResearchWorkspaceRecord record, IReadOnlyDictionary<int, int> accounts) => new()
    {
        AccountId = accounts[record.AccountId],
        Changed = record.Changed.ToUniversalTime(),
        StateJson = record.State.GetRawText(),
    };

    public static MaintenanceSessionRecord ToRecord(MaintenanceSession session) => new()
    {
        Id = session.Id,
        OwnerId = session.OwnerId,
        VisibleDocumentCount = session.VisibleDocumentCount,
        State = session.State,
        Created = session.Created,
        Updated = session.Updated,
        Items = [.. session.Items.OrderBy(i => i.Rank).Select(i => new MaintenanceItemRecord
        {
            Id = i.Id,
            SuggestionId = i.SuggestionId,
            Kind = i.Kind,
            Impact = i.Impact,
            ImpactScore = i.ImpactScore,
            Rank = i.Rank,
            DocumentIds = i.DocumentIds,
            Evidence = Json(i.EvidenceJson)!.Value, // The column is required.
            Decision = i.Decision,
            State = i.State,
            Decided = i.Decided,
            StopAfter = i.StopAfter,
            Problem = i.Problem,
            Changes = [.. i.Changes.OrderBy(c => c.DocumentId).Select(c => new MaintenanceChangeRecord
            {
                Id = c.Id,
                DocumentId = c.DocumentId,
                Revision = c.Revision,
                Draft = Json(c.DraftJson)!.Value, // The column is required.
                State = c.State,
                CorrectionRevision = c.CorrectionRevision,
                Completed = c.Completed,
            })],
        })],
    };

    public static MaintenanceSession ToEntity(MaintenanceSessionRecord record, IReadOnlyDictionary<int, int> accounts)
    {
        var session = new MaintenanceSession
        {
            Id = record.Id,
            OwnerId = accounts[record.OwnerId],
            VisibleDocumentCount = record.VisibleDocumentCount,
            State = record.State,
            Created = record.Created.ToUniversalTime(),
            Updated = record.Updated.ToUniversalTime(),
        };
        foreach (var source in record.Items)
        {
            var item = new MaintenanceSessionItem
            {
                Id = source.Id,
                SessionId = record.Id,
                SuggestionId = source.SuggestionId,
                Kind = source.Kind,
                Impact = source.Impact,
                ImpactScore = source.ImpactScore,
                Rank = source.Rank,
                DocumentIds = [.. source.DocumentIds],
                EvidenceJson = source.Evidence.GetRawText(),
                Decision = source.Decision,
                State = source.State,
                Decided = source.Decided?.ToUniversalTime(),
                StopAfter = source.StopAfter,
                Problem = source.Problem,
            };
            foreach (var change in source.Changes)
                item.Changes.Add(new MaintenanceSessionChange
                {
                    Id = change.Id,
                    ItemId = source.Id,
                    DocumentId = change.DocumentId,
                    Revision = change.Revision,
                    DraftJson = change.Draft.GetRawText(),
                    State = change.State,
                    CorrectionRevision = change.CorrectionRevision,
                    Completed = change.Completed?.ToUniversalTime(),
                });
            session.Items.Add(item);
        }
        return session;
    }

    static JsonElement? Json(string? json) => json is null ? null : JsonElement.Parse(json);
}
