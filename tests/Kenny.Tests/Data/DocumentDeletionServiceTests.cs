using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Research;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Data;

public sealed class DocumentDeletionServiceTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Trash_rejects_stale_or_non_owned_selection_without_changing_any_document()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var archive = new TempFolder();
        var owner = Account("owner");
        var other = Account("other");
        var admin = Account("admin");
        admin.IsAdmin = true;
        var own = Document(owner.Id, "owned");
        var shared = Document(other.Id, "shared", householdVisible: true);
        await SeedAsync(database, [owner, other, admin], [own, shared]);
        var service = Service(database);
        await SaveSelectionAsync(database, owner.Id, [own.Id, shared.Id]);

        var expected = Selection(own, shared);
        var refused = await service.MoveSelectionToTrashAsync(expected, Session(owner), Ct);
        Assert.Equal(DocumentDeletionStatus.NotOwned, refused.Status);
        Assert.Null((await ReadAsync(database, own.Id)).TrashedAt);
        Assert.Null((await ReadAsync(database, shared.Id)).TrashedAt);

        await SaveSelectionAsync(database, owner.Id, [own.Id]);
        var stale = await service.MoveSelectionToTrashAsync([new(own.Id, own.Revision - 1)], Session(owner), Ct);
        Assert.Equal(DocumentDeletionStatus.SelectionChanged, stale.Status);
        var stampChanged = await service.MoveSelectionToTrashAsync(Selection(own), Session(owner) with { SecurityStamp = "stale" }, Ct);
        Assert.Equal(DocumentDeletionStatus.NotFound, stampChanged.Status);
        Assert.Null((await ReadAsync(database, own.Id)).TrashedAt);

        await SaveSelectionAsync(database, admin.Id, [shared.Id]);
        var adminRefused = await service.MoveSelectionToTrashAsync(Selection(shared), Session(admin), Ct);
        Assert.Equal(DocumentDeletionStatus.NotOwned, adminRefused.Status);
    }

    [Fact]
    public async Task Trashed_document_is_hidden_everywhere_and_restore_makes_the_same_record_visible_again()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var archive = new TempFolder();
        var owner = Account("owner");
        var other = Account("other");
        var document = Document(owner.Id, "visible");
        document.HouseholdVisible = true;
        document.Title = "Synthetic visible document";
        document.Assets.Add(new DocumentAsset
        {
            Kind = DocumentAssetKind.Original,
            Sha256 = new string('a', 64),
            MediaType = "application/pdf",
        });
        await SeedAsync(database, [owner, other], [document]);
        var service = Service(database);
        var reader = new DocumentReader(database);
        var search = new DocumentSearch(database);
        var workspace = new ResearchWorkspaceService(database, search, BlobStore(archive.Path), TimeProvider.System);
        await SaveSelectionAsync(database, owner.Id, [document.Id]);
        await SaveSelectionAsync(database, other.Id, [document.Id]);
        var asset = document.Assets[0].Id;

        Assert.Equal(DocumentDeletionStatus.Succeeded,
            (await service.MoveSelectionToTrashAsync(Selection(document), Session(owner), Ct)).Status);
        Assert.Null(await reader.GetAsync(document.Id, Session(owner), Ct));
        Assert.Null(await reader.GetAssetAsync(document.Id, asset, Session(other), Ct));
        Assert.Null(await new DocumentEditor(database, reader, TimeProvider.System).GetAsync(document.Id, Session(owner), Ct));
        Assert.Equal(ResearchSelectionStatus.SelectionChanged, (await workspace.ExportAsync(Session(other), Ct))!.Status);
        Assert.Null(await reader.GetAsync(document.Id, Session(other), Ct));
        Assert.Empty(await search.SearchAsync(new(), Session(owner), Ct));
        Assert.Empty(await search.SearchAsync(new(), Session(other), Ct));
        Assert.Empty((await workspace.GetAsync(Session(owner), Ct))!.State.SelectedIds);
        Assert.Equal(document.Id, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<TrashDocument>>(
            await service.TrashAsync(Session(owner), Ct))).Id);

        var trashed = await ReadAsync(database, document.Id);
        Assert.NotNull(trashed.TrashedAt);
        var restored = await service.RestoreAsync([new(document.Id, trashed.Revision)], Session(owner), Ct);
        Assert.Equal(DocumentDeletionStatus.Succeeded, restored.Status);
        Assert.NotNull(await reader.GetAsync(document.Id, Session(other), Ct));
        Assert.NotNull(await reader.GetAssetAsync(document.Id, asset, Session(other), Ct));
        Assert.Single(await search.SearchAsync(new(), Session(other), Ct));
        Assert.Equal(ResearchSelectionStatus.Ready, (await workspace.ExportAsync(Session(other), Ct))!.Status);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<TrashDocument>>(await service.TrashAsync(Session(owner), Ct)));
        // Trash and restore leave the revision, which counts corrections.
        Assert.Equal(1, (await ReadAsync(database, document.Id)).Revision);
    }

    [Fact]
    public async Task Trash_and_restore_refuse_a_changed_selection_a_disabled_account_and_another_owner()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("owner");
        var other = Account("other");
        var first = Document(owner.Id, "first");
        var second = Document(owner.Id, "second");
        var foreign = Document(other.Id, "foreign", householdVisible: true);
        foreign.TrashedAt = TimeProvider.System.GetUtcNow();
        await SeedAsync(database, [owner, other], [first, second, foreign]);
        var service = new DocumentDeletionService(database, TimeProvider.System);

        // The page showed one document, but the saved selection has two.
        await SaveSelectionAsync(database, owner.Id, [first.Id, second.Id]);
        Assert.Equal(DocumentDeletionStatus.SelectionChanged,
            (await service.MoveSelectionToTrashAsync(Selection(first), Session(owner), Ct)).Status);

        await using (var db = database.CreateDbContext())
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == owner.Id, Ct);
            account.Disabled = true;
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(DocumentDeletionStatus.NotFound,
            (await service.MoveSelectionToTrashAsync(Selection(first, second), Session(owner), Ct)).Status);
        var trash = await service.TrashAsync(Session(owner), Ct);
        Assert.NotNull(trash);
        Assert.Empty(trash);
        Assert.Null((await ReadAsync(database, first.Id)).TrashedAt);
        Assert.Null((await ReadAsync(database, second.Id)).TrashedAt);

        await using (var db = database.CreateDbContext())
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == owner.Id, Ct);
            account.Disabled = false;
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(DocumentDeletionStatus.NotOwned,
            (await service.RestoreAsync(Selection(foreign), Session(owner), Ct)).Status);
        Assert.Equal(DocumentDeletionStatus.NotOwned,
            (await service.RestoreAsync(Selection(first, foreign), Session(other), Ct)).Status);
        Assert.Equal(DocumentDeletionStatus.NotTrashed,
            (await service.RestoreAsync(Selection(first), Session(owner), Ct)).Status);
        Assert.NotNull((await ReadAsync(database, foreign.Id)).TrashedAt);
        Assert.Equal(DocumentDeletionStatus.Succeeded,
            (await service.RestoreAsync(Selection(foreign), Session(other), Ct)).Status);
        Assert.Null((await ReadAsync(database, foreign.Id)).TrashedAt);
    }

    static DocumentDeletionService Service(TestDatabase database) => new(database, TimeProvider.System);

    static ArchiveBlobStore BlobStore(string root) => new(Path.Combine(root, "archive"));

    static async Task SeedAsync(
        TestDatabase database,
        IEnumerable<Account> accounts,
        IEnumerable<Document> documents,
        IEnumerable<Job>? jobs = null)
    {
        await using var db = database.CreateDbContext();
        db.Accounts.AddRange(accounts);
        db.Documents.AddRange(documents);
        if (jobs is not null)
            db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync(Ct);
    }

    static async Task SaveSelectionAsync(TestDatabase database, int accountId, IReadOnlyList<Guid> ids)
    {
        await using var db = database.CreateDbContext();
        var workspace = await db.ResearchWorkspaces.SingleOrDefaultAsync(item => item.AccountId == accountId, Ct);
        var stateJson = JsonSerializer.Serialize(new ResearchWorkspaceState { SelectedIds = ids }, Json);
        if (workspace is null)
        {
            db.ResearchWorkspaces.Add(new ResearchWorkspace
            {
                AccountId = accountId,
                StateJson = stateJson,
                Changed = TimeProvider.System.GetUtcNow(),
            });
        }
        else
        {
            workspace.StateJson = stateJson;
            workspace.Changed = TimeProvider.System.GetUtcNow();
        }
        await db.SaveChangesAsync(Ct);
    }

    static async Task<Document> ReadAsync(TestDatabase database, Guid id)
    {
        await using var db = database.CreateDbContext();
        return await db.Documents.AsNoTracking().SingleAsync(document => document.Id == id, Ct);
    }

    static DocumentMutationSelection[] Selection(params Document[] documents) =>
        documents.Select(document => new DocumentMutationSelection(document.Id, document.Revision)).ToArray();

    static Document Document(int ownerId, string suffix, bool householdVisible = false) =>
        new()
        {
            OwnerId = ownerId,
            HouseholdVisible = householdVisible,
            Source = "synthetic",
            SourceItemId = suffix,
            Title = suffix,
            Revision = 1,
        };

    static Account Account(string name) =>
        new()
        {
            Id = name switch { "owner" => 1, "other" => 2, "admin" => 3, _ => 4 },
            Username = name,
            NormalizedUsername = name.ToUpperInvariant(),
            DisplayName = name,
            SecurityStamp = name + "-stamp",
        };

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);
}
