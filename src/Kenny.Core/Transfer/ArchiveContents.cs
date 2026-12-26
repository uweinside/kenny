using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Research;
using Kenny.Core.Transfer.V1;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Kenny.Core.Transfer;

/// <summary>
/// Turns an archive's records into Kenny's rows, checking each one on the way: types and values, lengths, uniqueness
/// and every reference. The check before a restore and the restore itself both read through here, so what passed the
/// check is what gets restored. Memory grows with the number of records (IDs), not with their content.
/// </summary>
internal sealed partial class ArchiveContents(ArchiveReader reader, IModel model, string embeddingModel)
{
    // Leaves room for new rows above the restored IDs.
    const int MaxId = 2_000_000_000;
    const long MaxLongId = 1L << 62;
    const int MaxAccounts = 1_000;
    const int VectorDimensions = 1024;

    // Accounts, settings, tags and saved views stay in memory as a whole. Together they are a few kilobytes for a person.
    const long MaxWholeBytes = 64 * 1024 * 1024;

    readonly HashSet<ArchiveBlob> _blobs = [];
    readonly Dictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    readonly Dictionary<Type, long> _counts = [];
    // Child rows without an ID of their own are numbered in the order of the archive, which keeps that order.
    int _subject;
    int _evidence;
    long _check;
    long _keys;
    long _wholeBytes;

    /// <summary>The accounts, read first because everything else refers to them.</summary>
    public IReadOnlyList<AccountRecord> Accounts { get; private set; } = [];

    public IReadOnlyList<SettingsRecord> Settings { get; private set; } = [];

    /// <summary>The stored files that documents and uploads refer to; complete after <see cref="ReadAsync"/>.</summary>
    public IReadOnlySet<ArchiveBlob> Blobs => _blobs;

    /// <summary>How many rows of each type <see cref="ReadAsync"/> has returned.</summary>
    public long Count<T>() => _counts.GetValueOrDefault(typeof(T));
    public long TrashedDocuments { get; private set; }
    public long Pages { get; private set; }
    public long OpenJobs { get; private set; }

    /// <summary>Jobs that were being scanned or processed during the export.</summary>
    public long InterruptedJobs { get; private set; }

    /// <summary>
    /// Documents that <see cref="DocumentEmbeddingIndex.PendingAsync(int, CancellationToken)"/> would index again after a
    /// restore, by the same rules: outside the trash, without current vectors for the title and every text.
    /// </summary>
    public long DocumentsToIndex { get; private set; }

    /// <summary>The size of the row that <see cref="ReadAsync"/> returned last, as it stands in the archive.</summary>
    public long RowBytes => reader.RecordBytes;

    public bool HasJob(string jobId) => _jobs.TryGetValue(jobId, out var state) && state != JobState.Cancelled;

    /// <summary>Reads and checks accounts and settings.</summary>
    public async Task ReadPeopleAsync(CancellationToken cancellationToken)
    {
        var accounts = new List<AccountRecord>();
        var ids = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var account in reader.ReadRecordsAsync<AccountRecord>(DataFiles.Accounts, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.Accounts, accounts.Count + 1);
            Require(accounts.Count < MaxAccounts, where);
            KeepWhole(DataFiles.Accounts);
            Require(IsId(account.Id) && ids.Add(account.Id), where);
            Require(AccountService.IsUsername(account.Username) && !account.Username.Contains('\n')
                && names.Add(AccountService.Normalize(account.Username)) && AccountService.IsDisplayName(account.DisplayName), where);
            accounts.Add(account);
        }
        Accounts = accounts;

        var settings = new List<SettingsRecord>();
        await foreach (var section in reader.ReadRecordsAsync<SettingsRecord>(DataFiles.Settings, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.Settings, settings.Count + 1);
            KeepWhole(DataFiles.Settings);
            var kinds = (section.General is null ? 0 : 1) + (section.Scanners is null ? 0 : 1) + (section.ArchiveContext is null ? 0 : 1)
                + (section.ContextTagsAdded is null ? 0 : 1);
            // A newer Kenny's extra section has none of the known ones and was reported as unknown content.
            if (kinds == 0 && reader.Unknown.Contains(DataFiles.Settings))
                continue;
            Require(kinds == 1 && section.ContextTagsAdded is not false, where);
            settings.Add(section);
            Require((section.General is null || settings.Count(s => s.General is not null) == 1)
                && (section.Scanners is null || settings.Count(s => s.Scanners is not null) == 1)
                && (section.ArchiveContext is null || settings.Count(s => s.ArchiveContext is not null) == 1)
                && (section.ContextTagsAdded is null || settings.Count(s => s.ContextTagsAdded is not null) == 1), where);
        }
        Settings = settings;
    }

    /// <summary>
    /// Returns every row in an order in which each row's references come before it. <paramref name="accounts"/> maps the
    /// archive's account IDs to the accounts here; <paramref name="report"/> gets the number of documents read so far.
    /// </summary>
    public async IAsyncEnumerable<object> ReadAsync(IReadOnlyDictionary<int, int> accounts, Action<long> report,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var correspondents = new HashSet<int>();
        await foreach (var row in NamesAsync(DataFiles.Correspondents, correspondents, cancellationToken).ConfigureAwait(false))
            yield return Checked(new Correspondent { Id = row.Id, Name = row.Name }, DataFiles.Correspondents);
        var types = new HashSet<int>();
        await foreach (var row in NamesAsync(DataFiles.DocumentTypes, types, cancellationToken).ConfigureAwait(false))
            yield return Checked(new DocumentType { Id = row.Id, Name = row.Name }, DataFiles.DocumentTypes);

        var names = new HashSet<string>(StringComparer.Ordinal);
        var fields = new Dictionary<int, DocumentField>();
        await foreach (var row in reader.ReadRecordsAsync<FieldRecord>(DataFiles.Fields, cancellationToken).ConfigureAwait(false))
        {
            var field = new DocumentField { Id = row.Id, Name = row.Name, Kind = row.Kind };
            Require(IsId(row.Id) && IsText(row.Name) && names.Add(row.Name) && fields.TryAdd(row.Id, field), Where(DataFiles.Fields, fields.Count));
            yield return Checked(field, DataFiles.Fields);
        }

        names.Clear();
        var tags = new Dictionary<int, DocumentTag>();
        await foreach (var row in reader.ReadRecordsAsync<TagRecord>(DataFiles.Tags, cancellationToken).ConfigureAwait(false))
        {
            KeepWhole(DataFiles.Tags);
            var tag = RecordMapping.ToEntity(row, () => ++_subject);
            Require(IsId(row.Id) && IsText(row.Name) && names.Add(row.Name) && tags.TryAdd(row.Id, tag), Where(DataFiles.Tags, tags.Count));
            yield return Checked(tag, DataFiles.Tags);
        }

        await foreach (var row in reader.ReadRecordsAsync<JobRecord>(DataFiles.Jobs, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.Jobs, _jobs.Count + 1);
            Require(JobFolders.IsValidId(row.Id) && _jobs.TryAdd(row.Id, row.State) && row.Pages >= 0, where);
            if (row.State is not (JobState.Done or JobState.Cancelled))
                OpenJobs++;
            if (row.Scanning || row.State == JobState.Processing)
                InterruptedJobs++;
            yield return Checked(RecordMapping.ToEntity(row, row.OriginalFile is { } file ? Blob(file, original: true, where) : null), DataFiles.Jobs);
        }

        var documents = new Dictionary<Guid, Vectors>();
        var pages = new Dictionary<Guid, Guid>();
        var sources = new HashSet<(string, string, int)>();
        var ids = new HashSet<Guid>();
        await foreach (var row in reader.ReadRecordsAsync<DocumentRecord>(DataFiles.Documents, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.Documents, documents.Count + 1);
            Require(row.Id != Guid.Empty && row.Revision > 0
                && documents.TryAdd(row.Id, new Vectors { Revision = row.Revision, Trashed = row.TrashedAt is not null }), where);
            Require(IsSource(row.Source, row.SourceItemId, row.SourcePart) && sources.Add((row.Source, row.SourceItemId, row.SourcePart)), where);
            Keep(row.Pages.Count + row.Assets.Count + row.Corrections.Count, DataFiles.Documents);
            Refer(accounts.ContainsKey(row.OwnerId) && row.Corrections.All(c => accounts.ContainsKey(c.ReviewedById)), where);
            Refer(row.CorrespondentId is not { } correspondent || correspondents.Contains(correspondent), where);
            Refer(row.TypeId is not { } type || types.Contains(type), where);
            Refer(row.TagIds.All(tags.ContainsKey) && row.JobIds.All(_jobs.ContainsKey), where);
            Require(AreDistinct(row.TagIds) && AreDistinct(row.JobIds) && AreDistinct(row.Fields.Select(f => f.FieldId)), where);
            Refer(row.Fields.All(f => fields.ContainsKey(f.FieldId)), where);
            Require(row.Fields.All(f => fields[f.FieldId].Kind == f.Kind && IsValue(f)), where);
            Require(row.Pages.All(p => p.Number > 0 && p.SourceNumber > 0 && p.Id != Guid.Empty && pages.TryAdd(p.Id, row.Id))
                && AreDistinct(row.Pages.Select(p => p.Number)) && AreDistinct(row.Pages.Select(p => p.SourceNumber)), where);
            Require(row.Assets.All(a => ids.Add(a.Id) && IsText(a.MediaType) && a.Pages.All(p => p.Number > 0)
                && AreDistinct(a.Pages.Select(p => p.Number)) && AreDistinct(a.Pages.Select(p => p.PageId))), where);
            Refer(row.Assets.All(a => a.Pages.All(p => pages.TryGetValue(p.PageId, out var document) && document == row.Id)), where);
            Require(row.Corrections.All(c => ids.Add(c.Id)) && AreDistinct(row.Corrections.Select(c => c.Revision)), where);
            Require(row.SourceMetadata is not { } metadata || metadata.ValueKind == System.Text.Json.JsonValueKind.Object, where);
            Pages += row.Pages.Count;
            if (row.TrashedAt is not null)
                TrashedDocuments++;
            yield return Checked(RecordMapping.ToEntity(row, accounts, tags, fields,
                asset => Blob(asset.File, asset.Kind == DocumentAssetKind.Original, where), () => ++_evidence), DataFiles.Documents);
            report(documents.Count);
        }

        var texts = new HashSet<(Guid, PageTextEngine)>();
        await foreach (var row in reader.ReadRecordsAsync<PageTextRecord>(DataFiles.PageTexts, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.PageTexts, texts.Count + 1);
            Refer(pages.TryGetValue(row.PageId, out var document) && document == row.DocumentId, where);
            Require(texts.Add((row.PageId, row.Engine)), where);
            if (!string.IsNullOrWhiteSpace(row.Text))
                documents[row.DocumentId].Texts++;
            yield return Checked(new DocumentPageText { PageId = row.PageId, Engine = row.Engine, Text = row.Text }, DataFiles.PageTexts);
        }

        long number = 0;
        sources.Clear();
        ids.Clear();
        await foreach (var row in reader.ReadRecordsAsync<DeletedSourceRecord>(DataFiles.DeletedSources, cancellationToken).ConfigureAwait(false))
        {
            Require(ids.Add(row.Id) && IsSource(row.Source, row.SourceItemId, row.SourcePart)
                && sources.Add((row.Source, row.SourceItemId, row.SourcePart)), Where(DataFiles.DeletedSources, ++number));
            yield return Checked(RecordMapping.ToEntity(row), DataFiles.DeletedSources);
        }
        sources.Clear();

        number = 0;
        await foreach (var row in reader.ReadRecordsAsync<CorrectionRuleRecord>(DataFiles.CorrectionRules, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.CorrectionRules, ++number);
            Refer(accounts.ContainsKey(row.OwnerId), where);
            Require(ids.Add(row.Id) && IsText(row.Match) && IsText(row.Replacement)
                && (row.Target == CorrectionRuleTarget.CustomField) == IsText(row.TargetName), where);
            yield return Checked(RecordMapping.ToEntity(row, accounts), DataFiles.CorrectionRules);
        }

        await foreach (var row in PaperlessAsync(accounts, cancellationToken).ConfigureAwait(false))
            yield return row;

        number = 0;
        var tasks = new HashSet<long>();
        await foreach (var row in reader.ReadRecordsAsync<AiTaskRecord>(DataFiles.AiTasks, cancellationToken).ConfigureAwait(false))
        {
            Require(row.Id is > 0 and < MaxLongId && tasks.Add(row.Id), Where(DataFiles.AiTasks, ++number));
            yield return Checked(RecordMapping.ToEntity(row, () => ++_check), DataFiles.AiTasks);
        }
        number = 0;
        await foreach (var row in reader.ReadRecordsAsync<CostRecord>(DataFiles.Costs, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.Costs, ++number);
            Refer(row.TaskId is not { } task || tasks.Contains(task), where);
            // The daily limit sums these; a negative amount would raise it.
            Require(row.MicroUsd is >= 0 and < MaxLongId / 1_000_000 && row.Units >= 0, where);
            yield return Checked(RecordMapping.ToEntity(row, number), DataFiles.Costs);
        }

        number = 0;
        var owners = new HashSet<int>();
        await foreach (var row in reader.ReadRecordsAsync<ResearchWorkspaceRecord>(DataFiles.ResearchWorkspaces, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.ResearchWorkspaces, ++number);
            KeepWhole(DataFiles.ResearchWorkspaces);
            Refer(accounts.ContainsKey(row.AccountId), where);
            Require(owners.Add(row.AccountId) && ResearchWorkspaceService.IsReadable(row.State.GetRawText()), where);
            yield return Checked(RecordMapping.ToEntity(row, accounts), DataFiles.ResearchWorkspaces);
        }
        number = 0;
        await foreach (var row in reader.ReadRecordsAsync<MaintenanceSessionRecord>(DataFiles.MaintenanceSessions, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.MaintenanceSessions, ++number);
            Keep(row.Items.Sum(i => 1 + i.Changes.Count), DataFiles.MaintenanceSessions);
            Refer(accounts.ContainsKey(row.OwnerId), where);
            Require(ids.Add(row.Id) && row.Items.All(i => ids.Add(i.Id) && i.Changes.All(c => ids.Add(c.Id))
                && AreDistinct(i.Changes.Select(c => c.DocumentId))) && AreDistinct(row.Items.Select(i => i.Rank)), where);
            var session = RecordMapping.ToEntity(row, accounts);
            Require(session.Items.All(MaintenanceSessionService.IsReadable), where);
            yield return Checked(session, DataFiles.MaintenanceSessions);
        }

        // Last, because the restore has to rebuild their index.
        number = 0;
        // The vectors of a document stand together, so repeated ones are found without keeping every key.
        var indexed = new HashSet<Guid>();
        var keys = new HashSet<(string Model, string SourceId)>();
        Guid? last = null;
        await foreach (var row in reader.ReadRecordsAsync<EmbeddingRecord>(DataFiles.Embeddings, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.Embeddings, ++number);
            Refer(documents.TryGetValue(row.DocumentId, out var vectors) && (row.PageId is not { } page || pages.TryGetValue(page, out var document) && document == row.DocumentId), where);
            Require((row.PageId is null) == (row.Engine is null) && (row.PageId is null) == (row.SourceId == "metadata") && IsText(row.Model), where);
            if (row.DocumentId != last)
            {
                Require(indexed.Add(row.DocumentId), where);
                keys.Clear();
                last = row.DocumentId;
            }
            Keep(1, DataFiles.Embeddings);
            CheckLengths(RecordMapping.ToEntity(row with { Vector = [] }, number), DataFiles.Embeddings);
            Require(keys.Add((row.Model, row.SourceId)), where);
            // Vectors of another size belong to an index this Kenny does not have. They are derived, so it makes its own.
            if (row.Vector.Length != VectorDimensions * sizeof(float))
                continue;
            if (row.Model == embeddingModel && row.PageId is not null)
                vectors!.Indexed++;
            else if (row.Model == embeddingModel && row.DocumentRevision == vectors!.Revision)
                vectors.Title = true;
            var embedding = RecordMapping.ToEntity(row, number);
            Require(IsFinite(embedding.Vector.Memory.Span), where);
            yield return Checked(embedding, DataFiles.Embeddings);
        }
        DocumentsToIndex = documents.Values.Count(d => !d.Trashed && (!d.Title || d.Texts != d.Indexed));
    }

    /// <summary>What a document needs to be found by meaning, and what the archive has of it.</summary>
    sealed class Vectors
    {
        public required int Revision { get; init; }
        public required bool Trashed { get; init; }
        public bool Title { get; set; }
        public int Texts { get; set; }
        public int Indexed { get; set; }
    }

    async IAsyncEnumerable<object> PaperlessAsync(IReadOnlyDictionary<int, int> accounts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var imports = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in reader.ReadRecordsAsync<PaperlessImportRecord>(DataFiles.PaperlessImports, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.PaperlessImports, imports.Count + 1);
            Refer(accounts.ContainsKey(row.OwnerId), where);
            Require(imports.Add(row.Id) && IsText(row.SourceNamespace) && names.Add(row.SourceNamespace), where);
            yield return Checked(RecordMapping.ToEntity(row, accounts), DataFiles.PaperlessImports);
        }
        long number = 0;
        var items = new HashSet<(Guid, string, int)>();
        await foreach (var row in reader.ReadRecordsAsync<PaperlessImportItemRecord>(DataFiles.PaperlessImportItems, cancellationToken).ConfigureAwait(false))
        {
            var where = Where(DataFiles.PaperlessImportItems, ++number);
            Refer(imports.Contains(row.ImportId), where);
            Require(IsText(row.SourceItemId) && row.SourcePart > 0 && items.Add((row.ImportId, row.SourceItemId, row.SourcePart)), where);
            yield return Checked(RecordMapping.ToEntity(row), DataFiles.PaperlessImportItems);
        }
        number = 0;
        await foreach (var row in reader.ReadRecordsAsync<PaperlessImportIssueRecord>(DataFiles.PaperlessImportIssues, cancellationToken).ConfigureAwait(false))
        {
            Refer(imports.Contains(row.ImportId), Where(DataFiles.PaperlessImportIssues, ++number));
            yield return Checked(RecordMapping.ToEntity(row, number), DataFiles.PaperlessImportIssues);
        }
    }

    async IAsyncEnumerable<NameRecord> NamesAsync(string path, HashSet<int> ids, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in reader.ReadRecordsAsync<NameRecord>(path, cancellationToken).ConfigureAwait(false))
        {
            Require(IsId(row.Id) && ids.Add(row.Id) && IsText(row.Name) && names.Add(row.Name), Where(path, ids.Count));
            yield return row;
        }
    }

    /// <summary>Resolves an archive path to the digest of a file that is there and in the right namespace.</summary>
    string Blob(string path, bool original, string where)
    {
        Refer(ArchiveFormat.TryBlob(path, out var isOriginal, out var sha256) && isOriginal == original && reader.Contains(path), where);
        _blobs.Add(new(original, Sha256Digest.Parse(sha256)));
        return sha256;
    }

    /// <summary>Counts the row and checks its text against the column lengths, including its child rows.</summary>
    T Checked<T>(T entity, string path) where T : class
    {
        Keep(1, path);
        _counts[typeof(T)] = _counts.GetValueOrDefault(typeof(T)) + 1;
        CheckLengths(entity, path);
        return entity;
    }

    /// <summary>Counts what stays in memory. Records are small and compress well, so the size of an archive does not limit them.</summary>
    void Keep(long keys, string path)
    {
        if ((_keys += keys) > reader.MaxKeys)
            throw new TransferException(TransferProblem.TooLarge, path);
    }

    /// <summary>Counts a record that stays in memory with its content.</summary>
    void KeepWhole(string path)
    {
        if ((_wholeBytes += reader.RecordBytes) > MaxWholeBytes)
            throw new TransferException(TransferProblem.TooLarge, path);
    }

    void CheckLengths(object entity, string path)
    {
        var type = model.FindEntityType(entity.GetType()) ?? throw new InvalidOperationException("The row's type is not in the model.");
        foreach (var property in type.GetProperties())
        {
            if (property.PropertyInfo is { } info && info.PropertyType == typeof(string) && property.GetMaxLength() is { } max
                && info.GetValue(entity) is string text && text.Length > max && text.EnumerateRunes().Count() > max)
                throw new TransferException(TransferProblem.InvalidRecord, $"{path}, {property.Name}");
        }
        foreach (var navigation in type.GetNavigations())
        {
            if (navigation.IsCollection && navigation.PropertyInfo?.GetValue(entity) is System.Collections.IEnumerable children)
                foreach (var child in children)
                    CheckLengths(child, path);
        }
    }

    // Mirrors ck_document_field_values_kind.
    static bool IsValue(FieldValueRecord value)
    {
        var set = (value.Text is null ? 0 : 1) + (value.Date is null ? 0 : 1) + (value.WholeNumber is null ? 0 : 1)
            + (value.Number is null ? 0 : 1) + (value.Boolean is null ? 0 : 1);
        return set == 1 && value.Kind switch
        {
            DocumentFieldKind.Text => value is { Text: not null, Currency: null },
            DocumentFieldKind.Date => value is { Date: not null, Currency: null },
            DocumentFieldKind.WholeNumber => value is { WholeNumber: not null, Currency: null },
            DocumentFieldKind.Number => value is { Number: not null, Currency: null },
            DocumentFieldKind.Boolean => value is { Boolean: not null, Currency: null },
            DocumentFieldKind.Money => value is { Number: not null, Currency: { } currency } && CurrencyCode().IsMatch(currency),
            _ => false,
        };
    }

    static bool IsFinite(ReadOnlySpan<float> values)
    {
        foreach (var value in values)
            if (!float.IsFinite(value))
                return false;
        return true;
    }

    static bool IsId(int id) => id is > 0 and <= MaxId;
    static bool IsText(string text) => !string.IsNullOrWhiteSpace(text);
    static bool IsSource(string source, string item, int part) => IsText(source) && IsText(item) && part > 0;
    static bool AreDistinct<T>(IEnumerable<T> values) => values.All(new HashSet<T>().Add);
    static string Where(string path, long record) => $"{path}, record {record}";

    static void Require(bool condition, string where)
    {
        if (!condition)
            throw new TransferException(TransferProblem.InvalidRecord, where);
    }

    static void Refer(bool condition, string where)
    {
        if (!condition)
            throw new TransferException(TransferProblem.BrokenReference, where);
    }

    [GeneratedRegex(@"^[A-Z]{3}\z")]
    private static partial Regex CurrencyCode();
}
