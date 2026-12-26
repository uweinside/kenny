using System.Collections.Concurrent;
using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Rules;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Jobs;

/// <summary>
/// Creates, stores and checks the <see cref="ReviewDraft"/> of a job (docs/design.md, "Review screen").
/// The first read fills it from the AI proposal with the values the checks accepted; held-back values stay empty.
/// </summary>
public sealed partial class ReviewDrafts(
    JobFolders folders,
    JobProcessor processor,
    ArchiveContextProvider contexts,
    JobStore store,
    ILogger<ReviewDrafts> logger)
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>The stored draft, or null before the review screen created one.</summary>
    public async Task<ReviewDraft?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        var json = await folders.ReadTextAsync(jobId, JobFolders.ReviewDraft, cancellationToken).ConfigureAwait(false);
        return json is null ? null : JsonSerializer.Deserialize<ReviewDraft>(json, Json);
    }

    /// <summary>The stored draft, or a new one from the proposal, stored at once so every device sees the same.</summary>
    public async Task<ReviewDraft> GetOrCreateAsync(string jobId, CancellationToken cancellationToken)
    {
        var opened = await OpenAsync(jobId, cancellationToken).ConfigureAwait(false);
        return opened.Save.Status switch
        {
            DraftSaveStatus.Saved => opened.Draft,
            DraftSaveStatus.Conflict => throw new InvalidOperationException($"The review draft for job {jobId} changed while it was being created."),
            _ => throw new IOException($"The review draft for job {jobId} could not be saved."),
        };
    }

    /// <summary>Loads a draft and exposes whether creating it for the first time could be saved.</summary>
    public Task<(ReviewDraft Draft, DraftSaveResult Save)> OpenAsync(string jobId, CancellationToken cancellationToken) =>
        WithDraftGateAsync(jobId, async () =>
        {
            if (await GetAsync(jobId, cancellationToken).ConfigureAwait(false) is { } draft)
                return (draft, new DraftSaveResult(DraftSaveStatus.Saved, draft));
            var proposal = await processor.ProposalAsync(jobId, cancellationToken).ConfigureAwait(false);
            draft = Create(proposal, contexts.Get());
            var save = await SaveCoreAsync(jobId, draft, cancellationToken).ConfigureAwait(false);
            return (draft, save);
        }, cancellationToken);

    /// <summary>
    /// Saves if the browser still has the stored revision. A conflict leaves the stored draft and the browser's edits unchanged.
    /// </summary>
    public Task<DraftSaveResult> SaveAsync(string jobId, ReviewDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return WithDraftGateAsync(jobId, () => SaveCoreAsync(jobId, draft, cancellationToken), cancellationToken);
    }

    /// <summary>Runs acceptance only while the expected revision is current and the complete draft is valid.</summary>
    public Task<JobCommandResult> AcceptIfCurrentAsync(
        string jobId,
        int expectedRevision,
        Func<ReviewDraft, Task<JobCommandResult>> accept,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accept);
        return WithDraftGateAsync(jobId, async () =>
        {
            var draft = await GetAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (draft is null)
                return JobCommandResult.InvalidDraft;
            if (draft.Revision != expectedRevision)
                return JobCommandResult.StaleDraft;
            if (Validate(draft, contexts.Get()).Count > 0)
                return JobCommandResult.InvalidDraft;
            return await accept(draft).ConfigureAwait(false);
        }, cancellationToken);
    }

    // Folder cleanup takes the same gate as draft writes, before acquiring the job row lock.
    internal async Task<T> WithDraftGateAsync<T>(string jobId, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<DraftSaveResult> SaveCoreAsync(string jobId, ReviewDraft draft, CancellationToken cancellationToken)
    {
        var current = await GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is not { State: JobState.Review } ||
            (current is null ? draft.Revision != 0 : current.Revision != draft.Revision))
            return new DraftSaveResult(DraftSaveStatus.Conflict, current);
        var previous = draft.Revision;
        draft.Revision = Math.Max(current?.Revision ?? 0, previous) + 1;
        try
        {
            await folders.WriteAsync(jobId, JobFolders.ReviewDraft, JsonSerializer.SerializeToUtf8Bytes(draft, Json), cancellationToken)
                .ConfigureAwait(false);
            return new DraftSaveResult(DraftSaveStatus.Saved, draft);
        }
        catch (IOException ex)
        {
            draft.Revision = previous;
            LogSaveFailed(jobId, ex);
            return new DraftSaveResult(DraftSaveStatus.Failed);
        }
        catch (UnauthorizedAccessException ex)
        {
            draft.Revision = previous;
            LogSaveFailed(jobId, ex);
            return new DraftSaveResult(DraftSaveStatus.Failed);
        }
    }

    /// <summary>
    /// A draft from the proposal: the title without a trailing correspondent (OmNom <c>without_party</c>), the accepted
    /// values and an entry for every custom field of the context.
    /// </summary>
    public static ReviewDraft Create(Proposal? proposal, ArchiveContext? context)
    {
        var proposed = proposal?.Review?.Proposed;
        var reply = proposal?.Reply;
        var correspondent = proposed?.Correspondent ?? "";
        var draft = new ReviewDraft
        {
            Title = reply is null ? "" : Partners.WithoutParty(Text.Clean(reply.Title), [correspondent, reply.Correspondent]),
            Date = proposed?.Date ?? "",
            Correspondent = correspondent,
            DocumentType = proposed?.DocumentType ?? "",
            Summary = reply?.Summary.Trim() ?? "",
            OfferedTags = [],
        };
        draft.Tags.AddRange(proposed?.Tags.Distinct(StringComparer.Ordinal) ?? []);
        draft.Offer(proposal?.Review);
        var values = proposed?.Fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal) ?? [];
        foreach (var field in context?.CustomFields ?? [])
            draft.Fields.Add(new DraftField { Name = field.Name, Value = values.GetValueOrDefault(field.Name) ?? "" });
        // Fields the checks accepted that the context does not list (it changed meanwhile) are kept, so nothing is lost.
        foreach (var (name, value) in values.Where(v => draft.Fields.All(f => f.Name != v.Key)))
            draft.Fields.Add(new DraftField { Name = name, Value = value });
        return draft;
    }

    /// <summary>What stops the job from being accepted. Checked against <c>context.json</c> only, never Paperless (decision 24).</summary>
    public static IReadOnlyList<DraftProblem> Validate(ReviewDraft draft, ArchiveContext? context)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var problems = new List<DraftProblem>();
        var title = Text.Clean(draft.Title);
        if (title.Length == 0)
            problems.Add(new DraftProblem(DraftProblemKind.TitleMissing));
        else if (Text.Length(title) > PaperlessValues.MaxTextLength)
            problems.Add(new DraftProblem(DraftProblemKind.TitleTooLong));
        if (draft.Date.Trim().Length > 0 && Dates.ParseIso(draft.Date.Trim()) is null)
            problems.Add(new DraftProblem(DraftProblemKind.DateInvalid));

        foreach (var (label, name) in Labels(draft))
        {
            if (Text.Length(name) > PaperlessValues.MaxTextLength)
                problems.Add(new DraftProblem(DraftProblemKind.NameTooLong, label));
        }

        foreach (var field in draft.Fields.Where(f => f.Value.Trim().Length > 0))
        {
            var value = PaperlessValues.ForField(FieldType(field.Name, context), field.Value.Trim());
            if (value.Problem is { } problem)
                problems.Add(new DraftProblem(DraftProblemKind.FieldInvalid, field.Name, problem));
        }
        return problems;
    }

    /// <summary>The type of a custom field, from <c>context.json</c> (OmNom <c>FIELD_TYPES</c>), in Paperless's names.</summary>
    public static string FieldType(string name, ArchiveContext? context) => context?.CustomFieldKind(name) switch
    {
        "Geldbetrag" => "monetary",
        "Datum" => "date",
        _ => "string",
    };

    static IEnumerable<(string Label, string Name)> Labels(ReviewDraft draft)
    {
        if (Text.Clean(draft.Correspondent).Length > 0)
            yield return ("Korrespondent", Text.Clean(draft.Correspondent));
        if (Text.Clean(draft.DocumentType).Length > 0)
            yield return ("Typ", Text.Clean(draft.DocumentType));
        foreach (var tag in draft.Tags.Select(Text.Clean).Where(t => t.Length > 0))
            yield return ("Tag", tag);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not save the review draft for job {JobId}")]
    partial void LogSaveFailed(string jobId, Exception exception);
}
