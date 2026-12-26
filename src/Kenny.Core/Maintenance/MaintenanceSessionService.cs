using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Maintenance;

/// <summary>Persists M1 review decisions and applies only confirmed corrections through <see cref="DocumentEditor"/>.</summary>
public sealed class MaintenanceSessionService(
    IDbContextFactory<KennyDb> databases,
    MaintenanceSuggestionService suggestions,
    DocumentEditor editor,
    DocumentReader reader,
    TimeProvider time)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Returns the caller's latest stopped or active session, or starts one from a fresh M1 snapshot.</summary>
    public async Task<MaintenanceSessionSnapshot?> StartAsync(
        SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var existing = await Owned(db, caller).Where(s => s.State != MaintenanceSessionState.Completed)
            .OrderByDescending(s => s.Updated).ThenByDescending(s => s.Id).FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
            return await GetAsync(existing.Id, caller, cancellationToken).ConfigureAwait(false);

        var report = await suggestions.GetAsync(caller, cancellationToken).ConfigureAwait(false);
        if (!await CurrentAccountAsync(db, caller, cancellationToken).ConfigureAwait(false))
            return null;
        var now = time.GetUtcNow();
        var session = new MaintenanceSession
        {
            OwnerId = caller.Id,
            VisibleDocumentCount = report.VisibleDocumentCount,
            State = report.Suggestions.Count == 0 ? MaintenanceSessionState.Completed : MaintenanceSessionState.Active,
            Created = now,
            Updated = now,
        };
        foreach (var suggestion in report.Suggestions)
        {
            session.Items.Add(new MaintenanceSessionItem
            {
                SessionId = session.Id,
                SuggestionId = suggestion.Id,
                Kind = suggestion.Kind,
                Impact = suggestion.Impact,
                ImpactScore = suggestion.ImpactScore,
                Rank = suggestion.Rank,
                DocumentIds = suggestion.DocumentIds.ToArray(),
                EvidenceJson = EncodeEvidence(suggestion.Evidence),
                State = MaintenanceSessionItemState.Pending,
            });
        }
        db.MaintenanceSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Snapshot(session);
    }

    /// <summary>Returns one session without bypassing the owner's current account and security stamp.</summary>
    public async Task<MaintenanceSessionSnapshot?> GetAsync(
        Guid id, SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var session = await Owned(db, caller).AsNoTracking()
            .Include(s => s.Items.OrderBy(i => i.Rank)).ThenInclude(i => i.Changes.OrderBy(c => c.DocumentId))
            .SingleOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        return session is null ? null : Snapshot(session);
    }

    /// <summary>Returns the caller's newest maintenance session, including completed history.</summary>
    public async Task<MaintenanceSessionSnapshot?> LatestAsync(
        SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var id = await Owned(db, caller).OrderByDescending(s => s.Updated).ThenByDescending(s => s.Id)
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return id is null ? null : await GetAsync(id.Value, caller, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads the D8 editor snapshots for every document in one immutable item scope.</summary>
    public async Task<IReadOnlyList<DocumentEditorSnapshot>?> PreviewAsync(
        Guid sessionId, Guid itemId, SignedInUser? caller, CancellationToken cancellationToken)
    {
        var session = await GetAsync(sessionId, caller, cancellationToken).ConfigureAwait(false);
        var item = session?.Items.SingleOrDefault(i => i.Id == itemId);
        if (item is null)
            return null;
        var previews = new List<DocumentEditorSnapshot>(item.DocumentIds.Count);
        foreach (var id in item.DocumentIds)
        {
            var preview = await editor.GetAsync(id, caller, cancellationToken).ConfigureAwait(false);
            if (preview is null)
                return null;
            previews.Add(preview);
        }
        return previews;
    }

    /// <summary>Stops at the durable boundary; every completed item remains decided on the next open.</summary>
    public async Task<MaintenanceSessionSnapshot?> StopAsync(
        Guid id, SignedInUser? caller, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var session = await LoadAsync(db, id, caller, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return null;
        if (session.State == MaintenanceSessionState.Active)
        {
            session.State = MaintenanceSessionState.Stopped;
            session.Updated = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        return Snapshot(session);
    }

    /// <summary>Resumes a stopped session and reconciles or continues an already-confirmed item without another decision.</summary>
    public async Task<MaintenanceSessionCommandResult> ResumeAsync(
        Guid id, SignedInUser? caller, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var session = await LoadAsync(db, id, caller, cancellationToken).ConfigureAwait(false);
        if (session is null)
            return new(MaintenanceSessionCommandStatus.NotFound, null, []);
        if (session.State == MaintenanceSessionState.Completed)
            return new(MaintenanceSessionCommandStatus.Completed, Snapshot(session), []);
        session.State = MaintenanceSessionState.Active;
        session.Updated = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var applying = session.Items.FirstOrDefault(i => i.State == MaintenanceSessionItemState.Applying);
        if (applying is not null)
            return await ApplyAsync(session.Id, applying.Id, caller, cancellationToken).ConfigureAwait(false);
        return new(MaintenanceSessionCommandStatus.Saved, Snapshot(session), []);
    }

    /// <summary>
    /// Records confirm, skip or keep-separate once. Confirm requires a draft for every previewed document, preflights
    /// the whole scope, then applies and checkpoints each document through D8.
    /// </summary>
    public async Task<MaintenanceSessionCommandResult> DecideAsync(
        Guid sessionId,
        Guid itemId,
        MaintenanceSessionDecision decision,
        IReadOnlyList<MaintenanceSessionDraft> drafts,
        bool stopAfter,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        if (caller is null)
            return new(MaintenanceSessionCommandStatus.NotFound, null, []);
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var session = await LoadAsync(db, sessionId, caller, cancellationToken).ConfigureAwait(false);
        var item = session?.Items.SingleOrDefault(i => i.Id == itemId);
        if (session is null || item is null)
            return new(MaintenanceSessionCommandStatus.NotFound, null, []);
        if (item.Decision is not null || item.State != MaintenanceSessionItemState.Pending)
            return new(MaintenanceSessionCommandStatus.Invalid, Snapshot(session), []);
        if (session.State is MaintenanceSessionState.Completed or MaintenanceSessionState.Stopped)
            return new(MaintenanceSessionCommandStatus.Stopped, Snapshot(session), []);

        if (decision == MaintenanceSessionDecision.Confirm)
        {
            var command = await ConfirmAsync(session, item, drafts, stopAfter, caller, db, cancellationToken)
                .ConfigureAwait(false);
            if (command.Status != MaintenanceSessionCommandStatus.Saved)
                return command;
            return await ApplyAsync(session.Id, item.Id, caller, cancellationToken).ConfigureAwait(false);
        }

        item.Decision = decision;
        item.State = MaintenanceSessionItemState.Decided;
        item.Decided = time.GetUtcNow();
        item.StopAfter = stopAfter;
        session.Updated = item.Decided.Value;
        CompleteIfFinished(session);
        if (stopAfter && session.State != MaintenanceSessionState.Completed)
            session.State = MaintenanceSessionState.Stopped;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new(MaintenanceSessionCommandStatus.Saved, Snapshot(session), []);
    }

    async Task<MaintenanceSessionCommandResult> ConfirmAsync(
        MaintenanceSession session,
        MaintenanceSessionItem item,
        IReadOnlyList<MaintenanceSessionDraft> drafts,
        bool stopAfter,
        SignedInUser caller,
        KennyDb db,
        CancellationToken cancellationToken)
    {
        if (drafts.Count != item.DocumentIds.Length
            || drafts.Select(d => d.DocumentId).Distinct().Count() != item.DocumentIds.Length
            || drafts.Any(d => !item.DocumentIds.Contains(d.DocumentId)))
            return new(MaintenanceSessionCommandStatus.Invalid, Snapshot(session), []);

        var checks = new List<MaintenanceSessionCheck>(drafts.Count);
        foreach (var input in drafts)
        {
            var result = await editor.CheckAsync(input.DocumentId, input.Draft, caller, cancellationToken)
                .ConfigureAwait(false);
            checks.Add(new(input.DocumentId, result.Status, result.Problems));
        }
        if (checks.Any(check => check.Status is not (DocumentCorrectionStatus.Unchanged)))
        {
            var status = checks.Any(c => c.Status == DocumentCorrectionStatus.NotFound)
                ? MaintenanceSessionCommandStatus.NotFound
                : checks.Any(c => c.Status == DocumentCorrectionStatus.Conflict)
                    ? MaintenanceSessionCommandStatus.Conflict
                    : MaintenanceSessionCommandStatus.Invalid;
            return new(status, Snapshot(session), checks);
        }

        item.Decision = MaintenanceSessionDecision.Confirm;
        item.State = MaintenanceSessionItemState.Applying;
        item.Decided = time.GetUtcNow();
        item.StopAfter = stopAfter;
        foreach (var input in drafts.OrderBy(d => d.DocumentId))
        {
            db.Add(new MaintenanceSessionChange
            {
                ItemId = item.Id,
                DocumentId = input.DocumentId,
                Revision = input.Draft.Revision,
                DraftJson = JsonSerializer.Serialize(input.Draft.Metadata, Json),
                State = MaintenanceSessionChangeState.Pending,
            });
        }
        session.Updated = item.Decided.Value;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new(MaintenanceSessionCommandStatus.Saved, Snapshot(session), checks);
    }

    async Task<MaintenanceSessionCommandResult> ApplyAsync(
        Guid sessionId, Guid itemId, SignedInUser? caller, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var session = await LoadAsync(db, sessionId, caller, cancellationToken).ConfigureAwait(false);
        var item = session?.Items.SingleOrDefault(i => i.Id == itemId);
        if (session is null || item is null || item.Decision != MaintenanceSessionDecision.Confirm)
            return new(MaintenanceSessionCommandStatus.NotFound, session is null ? null : Snapshot(session), []);

        foreach (var change in item.Changes.OrderBy(c => c.DocumentId))
        {
            if (change.State is MaintenanceSessionChangeState.Changed or MaintenanceSessionChangeState.Recovered
                or MaintenanceSessionChangeState.Unchanged)
                continue;
            var metadata = JsonSerializer.Deserialize<ReviewDraft>(change.DraftJson, Json)
                ?? throw new JsonException("Maintenance correction draft is invalid.");
            var draft = new DocumentCorrectionDraft { Revision = change.Revision };
            Copy(metadata, draft.Metadata);

            if (change.State == MaintenanceSessionChangeState.Attempting)
            {
                var current = await reader.GetAsync(change.DocumentId, caller, cancellationToken).ConfigureAwait(false);
                if (current is not null && current.Revision > change.Revision && DocumentEditor.Matches(draft, current))
                {
                    change.State = MaintenanceSessionChangeState.Recovered;
                    change.CorrectionRevision = current.Revision;
                    change.Completed = time.GetUtcNow();
                    session.Updated = change.Completed.Value;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                return await FailAsync(session, item, "conflict", db, cancellationToken).ConfigureAwait(false);
            }

            change.State = MaintenanceSessionChangeState.Attempting;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var result = await editor.CorrectAsync(change.DocumentId, draft, caller, cancellationToken).ConfigureAwait(false);
            if (result.Status is DocumentCorrectionStatus.Conflict or DocumentCorrectionStatus.NotFound
                or DocumentCorrectionStatus.Invalid)
            {
                var problem = result.Status == DocumentCorrectionStatus.Conflict ? "conflict"
                    : result.Status == DocumentCorrectionStatus.NotFound ? "not-found" : "invalid";
                return await FailAsync(session, item, problem, db, cancellationToken, result).ConfigureAwait(false);
            }
            var corrected = await reader.GetAsync(change.DocumentId, caller, cancellationToken).ConfigureAwait(false);
            change.State = result.Status == DocumentCorrectionStatus.Saved
                ? MaintenanceSessionChangeState.Changed
                : MaintenanceSessionChangeState.Unchanged;
            change.CorrectionRevision = result.Status == DocumentCorrectionStatus.Saved ? corrected?.Revision : null;
            change.Completed = time.GetUtcNow();
            session.Updated = change.Completed.Value;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        item.State = MaintenanceSessionItemState.Decided;
        item.Problem = null;
        session.Updated = time.GetUtcNow();
        CompleteIfFinished(session);
        if (item.StopAfter && session.State != MaintenanceSessionState.Completed)
            session.State = MaintenanceSessionState.Stopped;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new(MaintenanceSessionCommandStatus.Saved, Snapshot(session),
            item.StopAfter ? [] : []);
    }

    async Task<MaintenanceSessionCommandResult> FailAsync(
        MaintenanceSession session,
        MaintenanceSessionItem item,
        string problem,
        KennyDb db,
        CancellationToken cancellationToken,
        DocumentCorrectionResult? result = null)
    {
        item.State = MaintenanceSessionItemState.Failed;
        item.Problem = problem;
        session.State = MaintenanceSessionState.Stopped;
        session.Updated = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new(result?.Status == DocumentCorrectionStatus.Conflict
                || problem == "conflict" ? MaintenanceSessionCommandStatus.Conflict
                : result?.Status == DocumentCorrectionStatus.Invalid ? MaintenanceSessionCommandStatus.Invalid
                    : MaintenanceSessionCommandStatus.NotFound,
            Snapshot(session),
            result is null ? [] : item.Changes.Where(c => c.State == MaintenanceSessionChangeState.Attempting)
                .Select(c => new MaintenanceSessionCheck(c.DocumentId, result.Status, result.Problems)).ToArray());
    }

    static IQueryable<MaintenanceSession> Owned(KennyDb db, SignedInUser caller) =>
        db.MaintenanceSessions.Where(s => s.OwnerId == caller.Id
            && db.Accounts.Any(a => a.Id == caller.Id && !a.Disabled && a.SecurityStamp == caller.SecurityStamp));

    static async Task<MaintenanceSession?> LoadAsync(
        KennyDb db, Guid id, SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return null;
        return await Owned(db, caller).Include(s => s.Items.OrderBy(i => i.Rank)).ThenInclude(i => i.Changes)
            .SingleOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
    }

    static Task<bool> CurrentAccountAsync(KennyDb db, SignedInUser caller, CancellationToken cancellationToken) =>
        db.Accounts.AnyAsync(a => a.Id == caller.Id && !a.Disabled
            && a.SecurityStamp == caller.SecurityStamp, cancellationToken);

    static void CompleteIfFinished(MaintenanceSession session)
    {
        if (session.Items.All(i => i.State == MaintenanceSessionItemState.Decided))
            session.State = MaintenanceSessionState.Completed;
    }

    static MaintenanceSessionSnapshot Snapshot(MaintenanceSession session) =>
        new(session.Id, session.State, session.VisibleDocumentCount, session.Created, session.Updated,
            session.Items.OrderBy(i => i.Rank).Select(i => new MaintenanceSessionItemSnapshot(
                i.Id, i.SuggestionId, i.Kind, i.Impact, i.ImpactScore, i.Rank, i.DocumentIds,
                DecodeEvidence(i.EvidenceJson),
                i.Decision, i.State, i.StopAfter, i.Problem,
                i.Changes.OrderBy(c => c.DocumentId).Select(c =>
                    new MaintenanceSessionSnapshot.Change(c.DocumentId, c.State, c.CorrectionRevision, c.Completed))
                    .ToArray())).ToArray());

    static void Copy(ReviewDraft source, ReviewDraft target)
    {
        target.Revision = source.Revision;
        target.Title = source.Title;
        target.Date = source.Date;
        target.Correspondent = source.Correspondent;
        target.DocumentType = source.DocumentType;
        target.Summary = source.Summary;
        target.Tags.AddRange(source.Tags);
        target.Fields.AddRange(source.Fields.Select(f => new DraftField { Name = f.Name, Value = f.Value }));
    }

    static string EncodeEvidence(IReadOnlyList<MaintenanceEvidence> evidence) =>
        JsonSerializer.Serialize(evidence.Select(value => value switch
        {
            DuplicateOriginalEvidence duplicate => new EvidenceEnvelope(
                "duplicate-original", JsonSerializer.SerializeToElement(duplicate, Json)),
            CorrespondentVariantEvidence variant => new EvidenceEnvelope(
                "correspondent-variant", JsonSerializer.SerializeToElement(variant, Json)),
            MissingFieldEvidence missing => new EvidenceEnvelope(
                "missing-field", JsonSerializer.SerializeToElement(missing, Json)),
            PoorOcrEvidence poor => new EvidenceEnvelope(
                "poor-ocr", JsonSerializer.SerializeToElement(poor, Json)),
            _ => throw new JsonException("Unknown maintenance evidence type."),
        }), Json);

    /// <summary>Whether stored evidence and drafts from elsewhere can be read back here.</summary>
    internal static bool IsReadable(MaintenanceSessionItem item)
    {
        try
        {
            DecodeEvidence(item.EvidenceJson);
            return item.Changes.All(change => JsonSerializer.Deserialize<ReviewDraft>(change.DraftJson, Json) is not null);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    static MaintenanceEvidence[] DecodeEvidence(string json)
    {
        var envelopes = JsonSerializer.Deserialize<IReadOnlyList<EvidenceEnvelope>>(json, Json)
            ?? throw new JsonException("Maintenance suggestion evidence is invalid.");
        return envelopes.Select(envelope => envelope.Kind switch
        {
            "duplicate-original" => (MaintenanceEvidence)Read<DuplicateOriginalEvidence>(envelope.Data),
            "correspondent-variant" => (MaintenanceEvidence)Read<CorrespondentVariantEvidence>(envelope.Data),
            "missing-field" => (MaintenanceEvidence)Read<MissingFieldEvidence>(envelope.Data),
            "poor-ocr" => (MaintenanceEvidence)Read<PoorOcrEvidence>(envelope.Data),
            _ => throw new JsonException("Unknown maintenance evidence discriminator."),
        }).ToArray();
    }

    static T Read<T>(JsonElement value) where T : MaintenanceEvidence =>
        value.Deserialize<T>(Json) ?? throw new JsonException("Maintenance suggestion evidence is invalid.");

    sealed record EvidenceEnvelope(string Kind, JsonElement Data);
}
