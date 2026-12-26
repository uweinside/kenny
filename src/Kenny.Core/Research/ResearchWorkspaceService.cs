using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Research;

/// <summary>
/// Persists and resolves one archive-only research workspace per account. All reads and generated files apply the
/// archive access predicate to the currently authenticated account.
/// </summary>
public sealed class ResearchWorkspaceService(
    IDbContextFactory<KennyDb> databases,
    DocumentSearch search,
    ArchiveBlobStore blobs,
    TimeProvider time)
{
    const int MaximumSelection = 5_000;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Loads the saved state and returns a fresh grouped page of visible archive results.</summary>
    public async Task<ResearchWorkspaceSnapshot?> GetAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        var current = await CurrentAsync(caller, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var json = await db.ResearchWorkspaces.AsNoTracking().Where(w => w.AccountId == current.Id)
            .Select(w => w.StateJson).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var state = json is null ? new ResearchWorkspaceState() : ReadState(json);
        return await RefreshAsync(state, current, persist: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Saves filters, grouping and the visible selected IDs, then returns the refreshed archive results.</summary>
    public async Task<ResearchWorkspaceSnapshot?> SaveAsync(
        ResearchWorkspaceState state, SignedInUser? caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var current = await CurrentAsync(caller, cancellationToken).ConfigureAwait(false);
        return current is null ? null : await RefreshAsync(state, current, persist: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Exports metadata and available page text for exactly the persisted, still-visible selection.</summary>
    public async Task<ResearchSelectionResult?> ExportAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        var state = await LoadAsync(caller, cancellationToken).ConfigureAwait(false);
        if (state is null)
            return null;
        var (session, workspace) = state.Value;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var selected = workspace.SelectedIds.Distinct().ToArray();
        var documents = await VisibleSelection(db, selected, session, cancellationToken).ConfigureAwait(false);
        if (documents.Count != selected.Length)
            return new(ResearchSelectionStatus.SelectionChanged, []);

        var byId = documents.ToDictionary(d => d.Id);
        var ordered = selected.Select(id => byId[id]).Select(ToExport).ToArray();
        var export = new ResearchExport(1, time.GetUtcNow(), ordered);
        return new(ResearchSelectionStatus.Ready, JsonSerializer.SerializeToUtf8Bytes(export, Json));
    }

    /// <summary>Downloads all original assets for exactly the persisted, still-visible selected documents.</summary>
    public async Task<ResearchSelectionResult?> DownloadAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        var state = await LoadAsync(caller, cancellationToken).ConfigureAwait(false);
        if (state is null)
            return null;
        var (session, workspace) = state.Value;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var selected = workspace.SelectedIds.Distinct().ToArray();
        var documents = await VisibleSelection(db, selected, session, cancellationToken).ConfigureAwait(false);
        if (documents.Count != selected.Length)
            return new(ResearchSelectionStatus.SelectionChanged, []);

        var byId = documents.ToDictionary(d => d.Id);
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var id in selected)
            {
                var originals = byId[id].Assets.Where(a => a.Kind == DocumentAssetKind.Original)
                    .OrderBy(a => a.Id).ToArray();
                if (originals.Length == 0)
                    throw new InvalidDataException("A selected archive document has no original asset.");
                for (var index = 0; index < originals.Length; index++)
                {
                    var asset = originals[index];
                    var entry = zip.CreateEntry($"{id:N}-{index + 1}{Extension(asset.MediaType)}",
                        CompressionLevel.NoCompression);
                    await using var source = await blobs.OpenOriginalAsync(asset.Sha256, cancellationToken).ConfigureAwait(false);
                    await using var target = entry.Open();
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        return new(ResearchSelectionStatus.Ready, output.ToArray());
    }

    async Task<ResearchWorkspaceSnapshot> RefreshAsync(
        ResearchWorkspaceState state, SignedInUser caller, bool persist, CancellationToken cancellationToken)
    {
        Validate(state);
        var supported = state.GroupBy == ResearchGroupBy.Correspondent ? state with { GroupBy = ResearchGroupBy.None } : state;
        var normalized = await NormalizeSelectionAsync(supported, caller, cancellationToken).ConfigureAwait(false);
        var hits = await search.SearchAsync(normalized.Filters, caller, cancellationToken).ConfigureAwait(false);
        if (persist)
            await SaveStateAsync(normalized, caller.Id, cancellationToken).ConfigureAwait(false);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var ids = hits.Select(h => h.DocumentId).ToArray();
        var metadata = ids.Length == 0
            ? []
            : await DocumentReader.VisibleTo(db, caller).AsNoTracking().AsSplitQuery()
                .Where(d => ids.Contains(d.Id))
                .Select(d => new PreviewMetadata(
                    d.Id,
                    d.Summary,
                    d.Correspondent == null ? null : d.Correspondent.Name,
                    d.Type == null ? null : d.Type.Name,
                    d.Assets.Where(a => a.Kind == DocumentAssetKind.Preview).OrderBy(a => a.Id).Select(a => (Guid?)a.Id)
                        .FirstOrDefault(),
                    d.Tags.OrderBy(t => t.Name).Select(t => t.Name).ToArray()))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var byId = metadata.ToDictionary(d => d.Id);
        var previews = hits.Select(hit =>
        {
            byId.TryGetValue(hit.DocumentId, out var details);
            return new ResearchPreview(hit.DocumentId, hit.Title, details?.Summary ?? "", hit.DocumentDate,
                details?.Correspondent, details?.Type, details?.PreviewAssetId, hit.Match, details?.Tags ?? []);
        }).ToArray();
        var options = new ResearchFilterOptions(
            await db.Set<Correspondent>().AsNoTracking().OrderBy(c => c.Name)
                .Select(c => new DocumentDetails.Label(c.Id, c.Name)).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.Set<DocumentType>().AsNoTracking().OrderBy(t => t.Name)
                .Select(t => new DocumentDetails.Label(t.Id, t.Name)).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.Set<DocumentTag>().AsNoTracking().OrderBy(t => t.Name)
                .Select(t => new DocumentDetails.Label(t.Id, t.Name)).ToListAsync(cancellationToken).ConfigureAwait(false));
        var selected = normalized.SelectedIds.Count == 0
            ? []
            : await DocumentReader.VisibleTo(db, caller).AsNoTracking()
                .Where(d => normalized.SelectedIds.Contains(d.Id))
                .Select(d => new ResearchSelectedDocument(d.Id, d.Title, d.Revision, d.OwnerId == caller.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var selectedById = selected.ToDictionary(document => document.Id);
        var orderedSelection = normalized.SelectedIds.Where(selectedById.ContainsKey).Select(id => selectedById[id]).ToArray();
        return new(normalized, options, Group(previews, normalized.GroupBy), previews.Length, orderedSelection);
    }

    async Task<ResearchWorkspaceState> NormalizeSelectionAsync(
        ResearchWorkspaceState state, SignedInUser caller, CancellationToken cancellationToken)
    {
        var selected = state.SelectedIds.Distinct().ToArray();
        if (selected.Length == 0)
            return state with { SelectedIds = [] };
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var visible = await DocumentReader.VisibleTo(db, caller).Where(d => selected.Contains(d.Id))
            .Select(d => d.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var available = visible.ToHashSet();
        return state with { SelectedIds = selected.Where(available.Contains).ToArray() };
    }

    async Task<(SignedInUser Session, ResearchWorkspaceState Workspace)?> LoadAsync(
        SignedInUser? caller, CancellationToken cancellationToken)
    {
        var current = await CurrentAsync(caller, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var json = await db.ResearchWorkspaces.AsNoTracking().Where(w => w.AccountId == current.Id)
            .Select(w => w.StateJson).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var state = json is null ? new ResearchWorkspaceState() : ReadState(json);
        Validate(state);
        return (current, state);
    }

    async Task<SignedInUser?> CurrentAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var current = await db.Accounts.AsNoTracking().AnyAsync(a =>
            a.Id == caller.Id && !a.Disabled && a.SecurityStamp == caller.SecurityStamp, cancellationToken);
        return current ? caller : null;
    }

    async Task SaveStateAsync(ResearchWorkspaceState state, int accountId, CancellationToken cancellationToken)
    {
        var json = WriteState(state);
        var changed = time.GetUtcNow();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO research_workspaces (account_id, state_json, changed)
            VALUES ({accountId}, {json}::jsonb, {changed})
            ON CONFLICT (account_id) DO UPDATE
            SET state_json = EXCLUDED.state_json, changed = EXCLUDED.changed
            """, cancellationToken).ConfigureAwait(false);
    }

    internal static string WriteState(ResearchWorkspaceState state) => JsonSerializer.Serialize(state, Json);

    internal static ResearchWorkspaceState ReadState(string json)
    {
        var state = JsonSerializer.Deserialize<ResearchWorkspaceState>(json, Json)
            ?? throw new InvalidDataException("The research workspace state is invalid.");
        if (state.Filters is null || state.SelectedIds is null)
            throw new InvalidDataException("The research workspace state is incomplete.");
        return state;
    }

    /// <summary>Whether a stored state from elsewhere can be read back here.</summary>
    internal static bool IsReadable(string json)
    {
        try
        {
            Validate(ReadState(json));
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    static void Validate(ResearchWorkspaceState state)
    {
        if (!Enum.IsDefined(state.GroupBy) || !Enum.IsDefined(state.View) || state.SelectedIds.Count > MaximumSelection
            || state.SelectedIds.Any(id => id == Guid.Empty))
            throw new ArgumentException("Invalid research workspace state.", nameof(state));
    }

    static async Task<IReadOnlyList<Document>> VisibleSelection(
        KennyDb db, Guid[] selected, SignedInUser caller, CancellationToken cancellationToken)
    {
        if (selected.Length == 0)
            return [];
        return await DocumentReader.VisibleTo(db, caller).AsNoTracking().AsSplitQuery()
            .Where(d => selected.Contains(d.Id))
            .Include(d => d.Correspondent).Include(d => d.Type).Include(d => d.Tags)
            .Include(d => d.Fields).ThenInclude(f => f.Field)
            .Include(d => d.Pages).ThenInclude(p => p.Texts)
            .Include(d => d.Assets)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    static ResearchGroup[] Group(ResearchPreview[] previews, ResearchGroupBy mode)
    {
        if (mode == ResearchGroupBy.None)
            return previews.Length == 0 ? [] : [new(null, null, previews)];
        IEnumerable<IGrouping<object, ResearchPreview>> groups = mode switch
        {
            ResearchGroupBy.Type => previews.GroupBy(p => (object?)(p.Type ?? "") ?? ""),
            ResearchGroupBy.Month => previews.GroupBy(p => (object)(p.DocumentDate is { } date
                ? new DateOnly(date.Year, date.Month, 1) : DateOnly.MinValue)),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        return mode switch
        {
            ResearchGroupBy.Month => groups.OrderByDescending(g => (DateOnly)g.Key)
                .Select(g => new ResearchGroup(null, (DateOnly)g.Key == DateOnly.MinValue
                    ? null : (DateOnly)g.Key, g.ToArray())).ToArray(),
            _ => groups.OrderBy(g => (string)g.Key, StringComparer.Ordinal)
                .Select(g => new ResearchGroup((string)g.Key is { Length: > 0 } label ? label : null, null, g.ToArray()))
                .ToArray(),
        };
    }

    static ResearchExport.Document ToExport(Document document) =>
        new(
            document.Id,
            document.Source,
            document.SourceItemId,
            document.SourcePart,
            document.Title,
            document.Summary,
            document.DocumentDate,
            document.Correspondent?.Name,
            document.Type?.Name,
            document.Tags.OrderBy(t => t.Name).Select(t => t.Name).ToArray(),
            document.Fields.OrderBy(f => f.Field.Name).Select(f => new ResearchExport.Field(
                f.Field.Name, f.Kind.ToString(), f.Text, f.Date, f.WholeNumber, f.Number, f.Boolean, f.Currency)).ToArray(),
            document.Pages.OrderBy(p => p.Number).Select(p => new ResearchExport.Page(
                p.Id, p.Number, p.SourceNumber, p.Texts.OrderBy(t => t.Engine).Select(t =>
                    new ResearchExport.PageText(t.Engine.ToString(), t.Text)).ToArray())).ToArray(),
            document.Assets.OrderBy(a => a.Kind).ThenBy(a => a.Id).Select(a =>
                new ResearchExport.Asset(a.Id, a.Kind.ToString(), a.Sha256, a.MediaType)).ToArray());

    static string Extension(string mediaType) => mediaType switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/tiff" => ".tif",
        _ => ".bin",
    };

    sealed record PreviewMetadata(Guid Id, string Summary, string? Correspondent, string? Type, Guid? PreviewAssetId,
        string[] Tags);
}
