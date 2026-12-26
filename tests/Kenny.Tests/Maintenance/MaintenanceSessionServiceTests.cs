using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Maintenance;

public sealed class MaintenanceSessionServiceTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Session_stops_and_resumes_without_repeating_decisions_and_reports_exact_changes()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("maintenance-owner");
        var (firstId, secondId) = await AddInconsistentDocumentsAsync(database, owner, duplicate: true);
        var time = new FixedTime(new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero));
        var services = Services(database, time);

        var started = Assert.IsType<MaintenanceSessionSnapshot>(await services.Session.StartAsync(Session(owner), Ct));
        Assert.Equal(2, started.Items.Count);
        var duplicate = started.Items[0];
        Assert.Equal(MaintenanceSuggestionKind.DuplicateOriginal, duplicate.Kind);
        var stopped = await services.Session.DecideAsync(
            started.Id, duplicate.Id, MaintenanceSessionDecision.KeepSeparate, [], true, Session(owner), Ct);
        Assert.Equal(MaintenanceSessionCommandStatus.Saved, stopped.Status);
        Assert.Equal(MaintenanceSessionState.Stopped, stopped.Session!.State);
        Assert.Equal(MaintenanceSessionDecision.KeepSeparate, stopped.Session.Items[0].Decision);

        var restarted = Services(database, time);
        var reopened = Assert.IsType<MaintenanceSessionSnapshot>(
            await restarted.Session.LatestAsync(Session(owner), Ct));
        Assert.Equal(started.Id, reopened.Id);
        Assert.Equal(MaintenanceSessionDecision.KeepSeparate, reopened.Items[0].Decision);
        Assert.DoesNotContain(reopened.Items[0].Changes, change =>
            change.State is MaintenanceSessionChangeState.Changed or MaintenanceSessionChangeState.Recovered);

        var repeated = await restarted.Session.DecideAsync(
            reopened.Id, duplicate.Id, MaintenanceSessionDecision.Skip, [], false, Session(owner), Ct);
        Assert.Equal(MaintenanceSessionCommandStatus.Invalid, repeated.Status);
        Assert.Equal(MaintenanceSessionDecision.KeepSeparate, repeated.Session!.Items[0].Decision);

        var resumed = await restarted.Session.ResumeAsync(reopened.Id, Session(owner), Ct);
        Assert.Equal(MaintenanceSessionCommandStatus.Saved, resumed.Status);
        var correspondent = resumed.Session!.Items[1];
        var previews = Assert.IsAssignableFrom<IReadOnlyList<DocumentEditorSnapshot>>(
            await restarted.Session.PreviewAsync(resumed.Session.Id, correspondent.Id, Session(owner), Ct));
        var drafts = previews.Select(preview =>
        {
            var draft = DocumentEditor.Draft(preview.Document);
            draft.Metadata.Correspondent = "Acme GmbH";
            return new MaintenanceSessionDraft(preview.Document.Id, draft);
        }).ToArray();

        var confirmed = await restarted.Session.DecideAsync(
            resumed.Session.Id, correspondent.Id, MaintenanceSessionDecision.Confirm,
            drafts, false, Session(owner), Ct);

        Assert.Equal(MaintenanceSessionCommandStatus.Saved, confirmed.Status);
        var complete = confirmed.Session!;
        Assert.Equal(MaintenanceSessionState.Completed, complete.State);
        var changed = complete.Items.SelectMany(i => i.Changes)
            .Where(c => c.State is MaintenanceSessionChangeState.Changed or MaintenanceSessionChangeState.Recovered)
            .Select(c => c.DocumentId).Order().ToArray();
        var unchanged = complete.Items.SelectMany(i => i.Changes)
            .Where(c => c.State == MaintenanceSessionChangeState.Unchanged)
            .Select(c => c.DocumentId).Order().ToArray();
        Assert.Equal(secondId, Assert.Single(changed));
        Assert.Single(unchanged);

        var first = Assert.IsType<DocumentDetails>(await restarted.Reader.GetAsync(firstId, Session(owner), Ct));
        var second = Assert.IsType<DocumentDetails>(await restarted.Reader.GetAsync(secondId, Session(owner), Ct));
        Assert.Equal("Acme GmbH", first.Correspondent?.Name);
        Assert.Equal("Acme GmbH", second.Correspondent?.Name);
        Assert.Equal(1, first.Corrections.Count + second.Corrections.Count);
    }

    [Fact]
    public async Task Restart_reconciles_a_D8_write_that_was_not_checkpointed()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("restart-owner");
        var (firstId, secondId) = await AddInconsistentDocumentsAsync(database, owner);
        var time = new FixedTime(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var services = Services(database, time);
        var started = Assert.IsType<MaintenanceSessionSnapshot>(await services.Session.StartAsync(Session(owner), Ct));
        var item = Assert.Single(started.Items);
        var previews = Assert.IsAssignableFrom<IReadOnlyList<DocumentEditorSnapshot>>(
            await services.Session.PreviewAsync(started.Id, item.Id, Session(owner), Ct));
        var drafts = previews.ToDictionary(
            preview => preview.Document.Id,
            preview => DocumentEditor.Draft(preview.Document));
        drafts[secondId].Metadata.Correspondent = "Acme GmbH";

        await using (var db = database.CreateDbContext())
        {
            var storedItem = await db.Set<MaintenanceSessionItem>().Include(i => i.Changes)
                .SingleAsync(i => i.Id == item.Id, Ct);
            var session = await db.MaintenanceSessions.SingleAsync(s => s.Id == started.Id, Ct);
            storedItem.Decision = MaintenanceSessionDecision.Confirm;
            storedItem.State = MaintenanceSessionItemState.Applying;
            storedItem.Decided = time.GetUtcNow();
            session.State = MaintenanceSessionState.Stopped;
            session.Updated = time.GetUtcNow();
            foreach (var pair in drafts.OrderBy(pair => pair.Key))
            {
                db.Add(new MaintenanceSessionChange
                {
                    ItemId = storedItem.Id,
                    DocumentId = pair.Key,
                    Revision = pair.Value.Revision,
                    DraftJson = JsonSerializer.Serialize(pair.Value.Metadata, Json),
                    State = pair.Key == secondId
                        ? MaintenanceSessionChangeState.Attempting
                        : MaintenanceSessionChangeState.Pending,
                });
            }
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(DocumentCorrectionStatus.Saved,
            (await services.Editor.CorrectAsync(secondId, drafts[secondId], Session(owner), Ct)).Status);

        var restarted = Services(database, time);
        var resumed = await restarted.Session.ResumeAsync(started.Id, Session(owner), Ct);

        Assert.Equal(MaintenanceSessionCommandStatus.Saved, resumed.Status);
        var complete = resumed.Session!;
        Assert.Equal(MaintenanceSessionState.Completed, complete.State);
        var firstChange = complete.Items.Single().Changes.Single(c => c.DocumentId == firstId);
        var secondChange = complete.Items.Single().Changes.Single(c => c.DocumentId == secondId);
        Assert.Equal(MaintenanceSessionChangeState.Unchanged, firstChange.State);
        Assert.Equal(MaintenanceSessionChangeState.Recovered, secondChange.State);
        Assert.Equal(2, secondChange.CorrectionRevision);
        var corrected = Assert.IsType<DocumentDetails>(await restarted.Reader.GetAsync(secondId, Session(owner), Ct));
        Assert.Single(corrected.Corrections);
    }

    [Fact]
    public async Task Null_or_stale_session_cannot_preview_or_resolve_scope()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = Account("private-owner");
        await AddInconsistentDocumentsAsync(database, owner);
        var services = Services(database, TimeProvider.System);
        var started = Assert.IsType<MaintenanceSessionSnapshot>(await services.Session.StartAsync(Session(owner), Ct));

        Assert.Null(await services.Session.GetAsync(started.Id, null, Ct));
        Assert.Null(await services.Session.GetAsync(
            started.Id, Session(owner) with { SecurityStamp = "stale" }, Ct));
        Assert.Null(await services.Session.PreviewAsync(
            started.Id, started.Items[0].Id, Session(owner) with { SecurityStamp = "stale" }, Ct));
    }

    static Bundle Services(TestDatabase database, TimeProvider time)
    {
        var reader = new DocumentReader(database);
        var editor = new DocumentEditor(database, reader, time);
        var session = new MaintenanceSessionService(
            database, new MaintenanceSuggestionService(database), editor, reader, time);
        return new(session, editor, reader);
    }

    static async Task<(Guid First, Guid Second)> AddInconsistentDocumentsAsync(
        TestDatabase database, Account owner, bool duplicate = false)
    {
        await using var db = database.CreateDbContext();
        db.Accounts.Add(owner);
        await db.SaveChangesAsync(Ct);
        var first = Document(owner.Id, "first", "First", "Acme GmbH");
        var second = Document(owner.Id, "second", "Second", "ACME-GmbH");
        if (duplicate)
        {
            var hash = new string('d', 64);
            first.Assets.Add(Original(hash));
            second.Assets.Add(Original(hash));
        }
        db.Documents.AddRange(first, second);
        await db.SaveChangesAsync(Ct);
        return (first.Id, second.Id);
    }

    static Document Document(int ownerId, string item, string title, string correspondent) =>
        new()
        {
            OwnerId = ownerId,
            Source = "synthetic-maintenance-session",
            SourceItemId = item,
            Title = title,
            Correspondent = new Correspondent { Name = correspondent },
        };

    static DocumentAsset Original(string hash) =>
        new()
        {
            Kind = DocumentAssetKind.Original,
            Sha256 = hash,
            MediaType = "application/pdf",
        };

    static Account Account(string username) =>
        new()
        {
            Username = username,
            NormalizedUsername = username.ToUpperInvariant(),
            DisplayName = "Synthetic " + username,
            SecurityStamp = "stamp-" + username,
        };

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);

    sealed record Bundle(
        MaintenanceSessionService Session,
        DocumentEditor Editor,
        DocumentReader Reader);
}
