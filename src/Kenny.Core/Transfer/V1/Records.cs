using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Ocr;
using Kenny.Core.Paperless;
using Kenny.Core.Rules;
using Kenny.Core.Tags;

namespace Kenny.Core.Transfer.V1;

// The published record shapes of archive version 1 (docs/portable-archive.md). They are a contract with archives that
// already exist: add optional members freely, but never rename, remove or reinterpret one. Numeric IDs are local to one
// archive; UUIDs and job IDs are global.

/// <summary>A person's name and preferences. Never a password hash or security stamp.</summary>
internal sealed record AccountRecord
{
    public required int Id { get; init; }
    public required string Username { get; init; }
    public required string DisplayName { get; init; }
    public required string Language { get; init; }
    public required bool IsAdmin { get; init; }
    public required bool Disabled { get; init; }
    public required DateTimeOffset Created { get; init; }
    public required DateTimeOffset Changed { get; init; }
    public DateTimeOffset? LastSignIn { get; init; }
    public string? LastScanner { get; init; }
    public string? LastPreset { get; init; }
}

/// <summary>One saved settings section; exactly one of the values is set.</summary>
internal sealed record SettingsRecord
{
    public required string ChangedBy { get; init; }
    public required DateTimeOffset Changed { get; init; }
    public GeneralSettingsRecord? General { get; init; }
    public IReadOnlyList<ScannerRecord>? Scanners { get; init; }

    /// <summary>The household's archive context, in the documented <c>context.json</c> shape.</summary>
    public JsonElement? ArchiveContext { get; init; }

    /// <summary>
    /// Always true: Kenny has added its tags for the people and things in the archive context. It does so once, so a tag
    /// that somebody removed since must not come back.
    /// </summary>
    public bool? ContextTagsAdded { get; init; }
}

internal sealed record GeneralSettingsRecord
{
    public string? DateFormat { get; init; }
    public string? TimeFormat { get; init; }
    public decimal? DailyLimitUsd { get; init; }
    public int? RetentionDays { get; init; }
    public int? SessionDays { get; init; }
}

internal sealed record ScannerRecord
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public required string EsclRoot { get; init; }
}

/// <summary>A correspondent or document type.</summary>
internal sealed record NameRecord
{
    public required int Id { get; init; }
    public required string Name { get; init; }
}

internal sealed record FieldRecord
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required DocumentFieldKind Kind { get; init; }
}

internal sealed record TagRecord
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required string Rule { get; init; }
    public required string Exclusion { get; init; }
    public required TagReach Reach { get; init; }
    public required TagMode Mode { get; init; }
    public required DateTimeOffset DefinitionChanged { get; init; }

    /// <summary>In the order the user gave them.</summary>
    public required IReadOnlyList<TagSubjectRecord> Subjects { get; init; }
}

internal sealed record TagSubjectRecord
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Terms { get; init; }
}

internal sealed record JobRecord
{
    public required string Id { get; init; }
    public required string User { get; init; }
    public required string Scanner { get; init; }
    public required string Preset { get; init; }
    public required JobSource Source { get; init; }
    public required ScanMode Mode { get; init; }
    public required JobState State { get; init; }
    public required bool Scanning { get; init; }
    public ScanProblem? ScanProblem { get; init; }
    public required int Pages { get; init; }
    public ProcessingStep? Step { get; init; }
    public ProcessingProblem? ProcessingProblem { get; init; }
    public required int BlankPages { get; init; }
    public PageTextEngine? TextSource { get; init; }
    public string? OriginalFileName { get; init; }

    /// <summary>The archive path of the exact uploaded file, if the job was an upload.</summary>
    public string? OriginalFile { get; init; }
    public required bool ExactDuplicate { get; init; }
    public MistralOcrProblem? MistralProblem { get; init; }
    public required int TesseractCharacters { get; init; }
    public required long TesseractMs { get; init; }
    public required int MistralCharacters { get; init; }
    public required int MistralPages { get; init; }
    public required long MistralMs { get; init; }
    public AnalysisProblem? AnalysisProblem { get; init; }
    public AnalysisProblem? TagProblem { get; init; }
    public int? PromptVersion { get; init; }
    public required int ChatPromptTokens { get; init; }
    public required int ChatCompletionTokens { get; init; }
    public required long ChatMs { get; init; }
    public string? ReviewedBy { get; init; }
    public DateTimeOffset? Reviewed { get; init; }
    public Guid? DocumentId { get; init; }
    public required long CostMicroUsd { get; init; }
    public required DateTimeOffset Created { get; init; }
    public required DateTimeOffset Updated { get; init; }
}

internal sealed record DocumentRecord
{
    public required Guid Id { get; init; }
    public required int OwnerId { get; init; }
    public required int Revision { get; init; }
    public required bool HouseholdVisible { get; init; }
    public required string Source { get; init; }
    public required string SourceItemId { get; init; }
    public required int SourcePart { get; init; }
    public DateTimeOffset? FiledAt { get; init; }
    public string? ReviewedBy { get; init; }
    public DateTimeOffset? ReviewedAt { get; init; }

    /// <summary>Set while the document is in the trash.</summary>
    public DateTimeOffset? TrashedAt { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public DateOnly? DocumentDate { get; init; }
    public int? CorrespondentId { get; init; }
    public int? TypeId { get; init; }
    public required IReadOnlyList<int> TagIds { get; init; }
    public required IReadOnlyList<FieldValueRecord> Fields { get; init; }
    public required IReadOnlyList<PageRecord> Pages { get; init; }
    public required IReadOnlyList<AssetRecord> Assets { get; init; }
    public required IReadOnlyList<string> JobIds { get; init; }
    public required IReadOnlyList<ReviewEvidenceRecord> ReviewEvidence { get; init; }
    public required IReadOnlyList<CorrectionRecord> Corrections { get; init; }

    /// <summary>What the source system knew about the document, kept as it was.</summary>
    public JsonElement? SourceMetadata { get; init; }
}

/// <summary>One typed value; the member for its kind is set. Decimals are exact, not binary floating point.</summary>
internal sealed record FieldValueRecord
{
    public required int FieldId { get; init; }
    public required DocumentFieldKind Kind { get; init; }
    public string? Text { get; init; }
    public DateOnly? Date { get; init; }
    public long? WholeNumber { get; init; }
    public decimal? Number { get; init; }
    public bool? Boolean { get; init; }
    public string? Currency { get; init; }
}

internal sealed record PageRecord
{
    public required Guid Id { get; init; }
    public required int Number { get; init; }
    public required int SourceNumber { get; init; }
}

internal sealed record AssetRecord
{
    public required Guid Id { get; init; }
    public required DocumentAssetKind Kind { get; init; }

    /// <summary>The archive path; the name before the extension is the file's SHA-256.</summary>
    public required string File { get; init; }
    public required string MediaType { get; init; }
    public required IReadOnlyList<AssetPageRecord> Pages { get; init; }
}

internal sealed record AssetPageRecord
{
    public required Guid PageId { get; init; }
    public required int Number { get; init; }
}

internal sealed record ReviewEvidenceRecord
{
    public required TargetKind Target { get; init; }
    public required string TargetName { get; init; }
    public required string Value { get; init; }
    public required string Quote { get; init; }
    public required EvidenceGrade EvidenceGrade { get; init; }
    public required ValueGrade Grade { get; init; }
    public ReviewReason? Reason { get; init; }
}

/// <summary>A person's confirmed correction, with the metadata before and after it.</summary>
internal sealed record CorrectionRecord
{
    public required Guid Id { get; init; }
    public required int Revision { get; init; }
    public required int ReviewedById { get; init; }
    public required string ReviewedBy { get; init; }
    public required DateTimeOffset ReviewedAt { get; init; }
    public required MetadataRecord Before { get; init; }
    public required MetadataRecord After { get; init; }
}

internal sealed record MetadataRecord
{
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public DateOnly? DocumentDate { get; init; }
    public string? Correspondent { get; init; }
    public string? Type { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public required IReadOnlyList<MetadataFieldRecord> Fields { get; init; }
}

internal sealed record MetadataFieldRecord
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required DocumentFieldKind Kind { get; init; }
    public required string Value { get; init; }
}

internal sealed record PageTextRecord
{
    public required Guid DocumentId { get; init; }
    public required Guid PageId { get; init; }
    public required PageTextEngine Engine { get; init; }
    public required string Text { get; init; }
}

internal sealed record EmbeddingRecord
{
    public required Guid DocumentId { get; init; }
    public Guid? PageId { get; init; }
    public PageTextEngine? Engine { get; init; }
    public required string SourceId { get; init; }
    public required string Model { get; init; }
    public required int DocumentRevision { get; init; }
    public required DateTimeOffset IndexedAt { get; init; }

    /// <summary>Base64 of the 32-bit little-endian floats.</summary>
    public required byte[] Vector { get; init; }
}

/// <summary>A source item whose document was removed for good and must not be filed again.</summary>
internal sealed record DeletedSourceRecord
{
    public required Guid Id { get; init; }
    public required string Source { get; init; }
    public required string SourceItemId { get; init; }
    public required int SourcePart { get; init; }
    public required DateTimeOffset DeletedAt { get; init; }
}

internal sealed record CorrectionRuleRecord
{
    public required Guid Id { get; init; }
    public required int OwnerId { get; init; }
    public required bool HouseholdVisible { get; init; }
    public required CorrectionRuleTarget Target { get; init; }
    public required string TargetName { get; init; }
    public required string Match { get; init; }
    public required string Replacement { get; init; }
    public string? Reason { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

internal sealed record PaperlessImportRecord
{
    public required Guid Id { get; init; }
    public required int OwnerId { get; init; }
    public required string SourceNamespace { get; init; }
    public required string PlanSha256 { get; init; }
    public required PaperlessImportMode Mode { get; init; }
    public required PaperlessImportJobState State { get; init; }
    public required int ExpectedSourceRows { get; init; }
    public required int ExpectedDocuments { get; init; }
    public required int ExpectedOriginalReferences { get; init; }
    public required int ExpectedDistinctOriginals { get; init; }
    public required int ExpectedTagAssignments { get; init; }
    public required int ExpectedFieldValues { get; init; }
    public required int ExpectedRelationshipReferences { get; init; }
    public required DateTimeOffset Created { get; init; }
    public required DateTimeOffset Updated { get; init; }
}

internal sealed record PaperlessImportItemRecord
{
    public required Guid ImportId { get; init; }
    public required string SourceItemId { get; init; }
    public required int SourcePart { get; init; }
    public required string ExpectedSha256 { get; init; }
    public required PaperlessImportCheckpointState State { get; init; }
    public required int Attempts { get; init; }
    public Guid? DocumentId { get; init; }
    public string? Problem { get; init; }
    public DateTimeOffset? Completed { get; init; }
}

internal sealed record PaperlessImportIssueRecord
{
    public required Guid ImportId { get; init; }
    public required PaperlessImportIssueOrigin Origin { get; init; }
    public required PaperlessImportReport.IssueKind Kind { get; init; }
    public required PaperlessImportReport.SourceKind Source { get; init; }
    public required int SourceId { get; init; }
    public required string Field { get; init; }
    public required string Reason { get; init; }
    public int? RelatedId { get; init; }
    public int? FieldId { get; init; }
}

internal sealed record AiTaskRecord
{
    public required long Id { get; init; }
    public required string Name { get; init; }
    public string? JobId { get; init; }
    public Guid? DocumentId { get; init; }
    public string? Source { get; init; }
    public string? SourceItemId { get; init; }
    public int? SourcePart { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required int PromptVersion { get; init; }
    public required string CheckVersion { get; init; }
    public required AiTaskState State { get; init; }
    public string? Outcome { get; init; }
    public required int Requests { get; init; }
    public required int PromptTokens { get; init; }
    public required int CompletionTokens { get; init; }
    public required long MicroUsd { get; init; }
    public required DateTimeOffset Started { get; init; }
    public DateTimeOffset? Completed { get; init; }
    public required IReadOnlyList<AiTaskCheckRecord> Checks { get; init; }
}

internal sealed record AiTaskCheckRecord
{
    public required string Check { get; init; }
    public required string Target { get; init; }
    public required string Decision { get; init; }
    public string? Reason { get; init; }
}

internal sealed record CostRecord
{
    public string? JobId { get; init; }
    public Guid? DocumentId { get; init; }
    public string? Source { get; init; }
    public string? SourceItemId { get; init; }
    public int? SourcePart { get; init; }

    /// <summary>The AI task that caused the cost.</summary>
    public long? TaskId { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required CostKind Kind { get; init; }
    public required DateTimeOffset Time { get; init; }
    public required bool Reserved { get; init; }
    public required int Units { get; init; }
    public required long MicroUsd { get; init; }
}

/// <summary>A person's saved research filters and selection, in Kenny's own shape.</summary>
internal sealed record ResearchWorkspaceRecord
{
    public required int AccountId { get; init; }
    public required DateTimeOffset Changed { get; init; }
    public required JsonElement State { get; init; }
}

internal sealed record MaintenanceSessionRecord
{
    public required Guid Id { get; init; }
    public required int OwnerId { get; init; }
    public required int VisibleDocumentCount { get; init; }
    public required MaintenanceSessionState State { get; init; }
    public required DateTimeOffset Created { get; init; }
    public required DateTimeOffset Updated { get; init; }
    public required IReadOnlyList<MaintenanceItemRecord> Items { get; init; }
}

internal sealed record MaintenanceItemRecord
{
    public required Guid Id { get; init; }
    public required string SuggestionId { get; init; }
    public required MaintenanceSuggestionKind Kind { get; init; }
    public required MaintenanceImpact Impact { get; init; }
    public required int ImpactScore { get; init; }
    public required int Rank { get; init; }
    public required IReadOnlyList<Guid> DocumentIds { get; init; }

    /// <summary>Why Kenny suggested it, in Kenny's own shape.</summary>
    public required JsonElement Evidence { get; init; }
    public MaintenanceSessionDecision? Decision { get; init; }
    public required MaintenanceSessionItemState State { get; init; }
    public DateTimeOffset? Decided { get; init; }
    public required bool StopAfter { get; init; }
    public string? Problem { get; init; }
    public required IReadOnlyList<MaintenanceChangeRecord> Changes { get; init; }
}

internal sealed record MaintenanceChangeRecord
{
    public required Guid Id { get; init; }
    public required Guid DocumentId { get; init; }
    public required int Revision { get; init; }

    /// <summary>The confirmed values, in Kenny's own shape.</summary>
    public required JsonElement Draft { get; init; }
    public required MaintenanceSessionChangeState State { get; init; }
    public int? CorrectionRevision { get; init; }
    public DateTimeOffset? Completed { get; init; }
}
