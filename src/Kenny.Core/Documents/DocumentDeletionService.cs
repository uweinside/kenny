using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Research;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Documents;

/// <summary>
/// Moves owned documents to the trash and restores them. Only the owner may do either; an administrator gets no
/// exception. Permanent removal is the administrator's garbage collection (<see cref="Maintenance.TrashCollector"/>).
/// </summary>
public sealed class DocumentDeletionService(IDbContextFactory<KennyDb> databases, TimeProvider time)
{
    const int MaximumSelection = 5_000;

    /// <summary>Returns only trashed documents owned by a current account.</summary>
    public async Task<IReadOnlyList<TrashDocument>?> TrashAsync(
        SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await DocumentReader.OwnedTrash(db, caller).AsNoTracking()
            .OrderByDescending(d => d.TrashedAt).ThenBy(d => d.Title).ThenBy(d => d.Id)
            .Select(d => new TrashDocument(d.Id, d.Title, d.TrashedAt!.Value, d.Revision, d.DocumentDate,
                d.Correspondent == null ? null : d.Correspondent.Name))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves exactly the persisted Research selection to the trash in one transaction and clears the selection.</summary>
    public async Task<DocumentDeletionResult> MoveSelectionToTrashAsync(
        IReadOnlyList<DocumentMutationSelection> expected,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        if (!TryNormalize(expected, out var selection))
            return new(DocumentDeletionStatus.SelectionChanged);
        if (caller is null)
            return new(DocumentDeletionStatus.NotFound);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await CurrentAccountAsync(db, caller, cancellationToken).ConfigureAwait(false))
            return new(DocumentDeletionStatus.NotFound);
        var workspace = await LoadWorkspaceAsync(db, caller.Id, cancellationToken).ConfigureAwait(false);
        if (workspace is null || !SameSelection(ResearchWorkspaceService.ReadState(workspace.StateJson).SelectedIds, selection))
            return new(DocumentDeletionStatus.SelectionChanged);
        var documents = await LockDocumentsAsync(db, selection.Select(item => item.DocumentId).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        var invalid = ValidateDocuments(documents, selection, caller.Id, trashed: false);
        if (invalid is { } invalidStatus)
            return new(invalidStatus);

        var now = time.GetUtcNow();
        // The revision counts corrections; trash and restore leave it, so embeddings and open drafts stay valid.
        foreach (var document in documents)
            document.TrashedAt = now;
        var state = ResearchWorkspaceService.ReadState(workspace.StateJson);
        workspace.StateJson = ResearchWorkspaceService.WriteState(state with { SelectedIds = [] });
        workspace.Changed = now;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(DocumentDeletionStatus.Succeeded, documents.Count);
    }

    /// <summary>Restores an exact selection from the owner's trash in one transaction.</summary>
    public async Task<DocumentDeletionResult> RestoreAsync(
        IReadOnlyList<DocumentMutationSelection> expected,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        if (!TryNormalize(expected, out var selection))
            return new(DocumentDeletionStatus.SelectionChanged);
        if (caller is null)
            return new(DocumentDeletionStatus.NotFound);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await CurrentAccountAsync(db, caller, cancellationToken).ConfigureAwait(false))
            return new(DocumentDeletionStatus.NotFound);
        var documents = await LockDocumentsAsync(db, selection.Select(item => item.DocumentId).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        var invalid = ValidateDocuments(documents, selection, caller.Id, trashed: true);
        if (invalid is { } invalidStatus)
            return new(invalidStatus);
        foreach (var document in documents)
            document.TrashedAt = null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(DocumentDeletionStatus.Succeeded, documents.Count);
    }

    static async Task<ResearchWorkspace?> LoadWorkspaceAsync(
        KennyDb db, int accountId, CancellationToken cancellationToken) =>
        await db.ResearchWorkspaces.FromSql(
            $"SELECT * FROM research_workspaces WHERE account_id = {accountId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    static Task<List<Document>> LockDocumentsAsync(
        KennyDb db, Guid[] ids, CancellationToken cancellationToken) =>
        db.Documents.FromSql($"SELECT * FROM documents WHERE id = ANY ({ids}) ORDER BY id FOR UPDATE")
            .ToListAsync(cancellationToken);

    static DocumentDeletionStatus? ValidateDocuments(
        List<Document> documents,
        IReadOnlyList<DocumentMutationSelection> expected,
        int ownerId,
        bool trashed)
    {
        if (documents.Count != expected.Count)
            return DocumentDeletionStatus.SelectionChanged;
        if (documents.Any(document => document.OwnerId != ownerId))
            return DocumentDeletionStatus.NotOwned;
        if (trashed && documents.Any(document => document.TrashedAt is null))
            return DocumentDeletionStatus.NotTrashed;
        if (!trashed && documents.Any(document => document.TrashedAt is not null))
            return DocumentDeletionStatus.SelectionChanged;
        var revisions = expected.ToDictionary(item => item.DocumentId, item => item.Revision);
        return documents.Any(document => document.Revision != revisions[document.Id])
            ? DocumentDeletionStatus.SelectionChanged : null;
    }

    // The row lock keeps the account from being disabled or signed out while the selection changes.
    static Task<bool> CurrentAccountAsync(KennyDb db, SignedInUser caller, CancellationToken cancellationToken) =>
        db.Accounts.FromSql(
            $"SELECT * FROM accounts WHERE id = {caller.Id} AND NOT disabled AND security_stamp = {caller.SecurityStamp} FOR UPDATE")
            .AnyAsync(cancellationToken);

    static bool TryNormalize(
        IReadOnlyList<DocumentMutationSelection> expected, out IReadOnlyList<DocumentMutationSelection> selection)
    {
        var valid = expected.Where(item => item.DocumentId != Guid.Empty && item.Revision > 0).ToArray();
        selection = valid.GroupBy(item => item.DocumentId).Select(group => group.First())
            .OrderBy(item => item.DocumentId).ToArray();
        return expected.Count > 0 && expected.Count <= MaximumSelection
            && selection.Count == expected.Count && valid.Length == expected.Count;
    }

    static bool SameSelection(
        IReadOnlyList<Guid> persisted, IReadOnlyList<DocumentMutationSelection> expected) =>
        persisted.Distinct().Order().SequenceEqual(expected.Select(item => item.DocumentId));
}
