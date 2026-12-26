namespace Kenny.Core.Transfer.V1;

/// <summary>The data files of version 1, in the order they are written and restored: referenced records come first.</summary>
internal static class DataFiles
{
    public const string Accounts = "data/accounts.ndjson";
    public const string Settings = "data/settings.ndjson";
    public const string Correspondents = "data/correspondents.ndjson";
    public const string DocumentTypes = "data/document-types.ndjson";
    public const string Fields = "data/fields.ndjson";
    public const string Tags = "data/tags.ndjson";
    public const string Jobs = "data/jobs.ndjson";
    public const string Documents = "data/documents.ndjson";
    public const string PageTexts = "data/page-texts.ndjson";
    public const string Embeddings = "data/embeddings.ndjson";
    public const string DeletedSources = "data/deleted-sources.ndjson";
    public const string CorrectionRules = "data/correction-rules.ndjson";
    public const string PaperlessImports = "data/paperless-imports.ndjson";
    public const string PaperlessImportItems = "data/paperless-import-items.ndjson";
    public const string PaperlessImportIssues = "data/paperless-import-issues.ndjson";
    public const string AiTasks = "data/ai-tasks.ndjson";
    public const string Costs = "data/costs.ndjson";
    public const string ResearchWorkspaces = "data/research-workspaces.ndjson";
    public const string MaintenanceSessions = "data/maintenance-sessions.ndjson";

    /// <summary>Every version 1 archive has all of them, even when empty, so a missing one means a damaged archive.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        Accounts, Settings, Correspondents, DocumentTypes, Fields, Tags, Jobs, Documents, PageTexts,
        DeletedSources, CorrectionRules, PaperlessImports, PaperlessImportItems, PaperlessImportIssues, AiTasks, Costs,
        ResearchWorkspaces, MaintenanceSessions, Embeddings,
    ];
}
