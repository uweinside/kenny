using System.Globalization;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Paperless;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Tags;

/// <summary>
/// Prepares and runs non-mutating tag-rule trials. The visible archive is read twice: once to choose a capped sample and
/// once to recheck access before any request. Only the tag task runs; no document, tag assignment or track record changes.
/// </summary>
public sealed class TagTrialService(
    IDbContextFactory<KennyDb> databases,
    TagAnalyzer analyzer,
    IOptionsMonitor<KennyOptions> options)
{
    public const int SampleLimit = 12;
    const int CandidateLimit = 1000;
    const int PositiveLimit = SampleLimit / 2;
    const decimal Micro = 1_000_000m;

    /// <summary>Builds the sample and conservative estimate without contacting the provider.</summary>
    public async Task<TagTrialPreparation> PrepareAsync(
        TagDefinition definition,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var normalized = TagStore.Normalize(definition);
        if (caller is null)
            return new(null, TagTrialProblem.NotAvailable);
        var problem = TagStore.ValidationProblem(normalized);
        if (problem is not null)
            return new(null, TagTrialProblem.InvalidDefinition, problem);
        if (!normalized.IsDefined)
            return new(null, TagTrialProblem.InvalidDefinition);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var candidates = await DocumentReader.VisibleTo(db, caller).AsNoTracking()
            .Where(document => document.ReviewedAt != null
                && (document.Pages.Any(page => page.Texts.Any(text => text.Text.Length > 0))
                    || document.SourceMetadataJson != null))
            .OrderByDescending(document => document.ReviewedAt)
            .Take(CandidateLimit)
            .Select(document => new Candidate(
                document.Id,
                document.Title,
                document.Summary,
                document.DocumentDate,
                document.Correspondent == null ? "" : document.Correspondent.Name,
                document.Type == null ? "" : document.Type.Name,
                document.Tags.Select(tag => tag.Name).ToArray(),
                document.ReviewedAt!.Value))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
            return new(null, TagTrialProblem.NoDocuments);

        var subjectWords = Words(normalized.Name + " " + normalized.Rule + " " + normalized.Exclusion
            + " " + string.Join(' ', normalized.Subjects.SelectMany(subject => subject.Terms.Prepend(subject.Name))));
        bool HasTag(Candidate candidate) => candidate.Tags.Any(tag =>
            tag == normalized.Name || normalized.MatchesYear(tag));
        var positives = candidates.Where(HasTag).ToList();
        var positiveParties = positives.Select(candidate => candidate.Correspondent).Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var positiveTypes = positives.Select(candidate => candidate.Type).Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var rankedNegative = candidates.Where(candidate => !HasTag(candidate))
            .Select(candidate => new
            {
                Candidate = candidate,
                Score = (positiveParties.Contains(candidate.Correspondent) ? 100 : 0)
                    + (positiveTypes.Contains(candidate.Type) ? 50 : 0)
                    + Words(candidate.Title + " " + candidate.Summary + " " + candidate.Correspondent).Count(subjectWords.Contains),
            })
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Candidate.ReviewedAt)
            .ThenBy(candidate => candidate.Candidate.Id)
            .Select(candidate => candidate.Candidate)
            .ToList();
        var selected = positives.OrderByDescending(candidate => candidate.ReviewedAt).ThenBy(candidate => candidate.Id)
            .Take(PositiveLimit).Concat(rankedNegative.Take(PositiveLimit)).ToList();
        if (selected.Count < SampleLimit)
        {
            selected.AddRange(positives.Except(selected).Take(SampleLimit - selected.Count));
            selected.AddRange(rankedNegative.Except(selected).Take(SampleLimit - selected.Count));
        }
        selected = selected.Take(SampleLimit).ToList();
        var ids = selected.Select(candidate => candidate.Id).ToList();
        var documents = await DocumentReader.VisibleTo(db, caller).AsNoTracking().AsSplitQuery()
            .Where(document => ids.Contains(document.Id))
            .Include(document => document.Pages).ThenInclude(page => page.Texts)
            .Include(document => document.Correspondent)
            .Include(document => document.Type)
            .ToDictionaryAsync(document => document.Id, cancellationToken).ConfigureAwait(false);
        var items = selected.Select(candidate =>
        {
            if (!documents.TryGetValue(candidate.Id, out var document))
                return null;
            var ocr = Ocr(document);
            if (ocr.Length == 0)
                return null;
            var proposal = Proposal(document);
            return new TagTrialItem(
                candidate.Id, document.Title, HasTag(candidate), ocr, proposal,
                Estimate(normalized, proposal, ocr));
        }).Where(item => item is not null).Select(item => item!).ToList();
        if (items.Count == 0)
            return new(null, TagTrialProblem.NoDocuments);
        var withTag = items.Count(item => item.HasTag);
        return new(new(
            Guid.NewGuid(), normalized, withTag, items.Count - withTag, items.Sum(item => item.EstimateUsd))
        { Items = items }, null);
    }

    /// <summary>
    /// Runs the unsaved definition after the caller confirms the estimate. Access is rechecked and a changed definition is
    /// refused. The accepted archive remains unchanged.
    /// </summary>
    public async Task<TagTrialResult> RunAsync(
        TagTrialPlan plan,
        TagDefinition definition,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(definition);
        if (caller is null)
            return new(TagTrialProblem.NotAvailable, [], 0, 0);
        var normalized = TagStore.Normalize(definition);
        if (!DefinitionsEqual(plan.Definition, normalized))
            return new(TagTrialProblem.Changed, [], 0, 0);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var visible = await DocumentReader.VisibleTo(db, caller).AsNoTracking()
            .Where(document => plan.Items.Select(item => item.DocumentId).Contains(document.Id))
            .Select(document => document.Id).ToHashSetAsync(cancellationToken).ConfigureAwait(false);
        if (visible.Count != plan.Items.Count)
            return new(TagTrialProblem.NotAvailable, [], 0, 0);

        var results = new List<TagTrialResultItem>();
        var cost = 0m;
        var requests = 0;
        foreach (var item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var answer = await analyzer.AnalyseTrialAsync(
                AiTaskSource.ForDocument(item.DocumentId), normalized, item.Ocr, item.Proposal, cancellationToken)
                .ConfigureAwait(false);
            cost += answer.CostUsd;
            requests += answer.Requests;
            if (answer.Problem is AnalysisProblem.DailyLimit)
                return new(TagTrialProblem.DailyLimit, results, cost, requests);
            if (answer.Problem is not null || answer.ReplyJson is null)
                return new(TagTrialProblem.Provider, results, cost, requests);
            var reply = TaggingReply.Read(answer.ReplyJson);
            var verdict = reply.Verdicts.Single();
            var outcome = verdict.Kind switch
            {
                TaggingVerdictKind.Yes when !item.HasTag => TagTrialOutcome.WouldGain,
                TaggingVerdictKind.Yes => TagTrialOutcome.Unchanged,
                TaggingVerdictKind.No when item.HasTag => TagTrialOutcome.WouldLose,
                TaggingVerdictKind.No => TagTrialOutcome.Unchanged,
                _ => TagTrialOutcome.Unclear,
            };
            results.Add(new(item.DocumentId, item.Title, item.HasTag, outcome, verdict.Reason, verdict.Quote));
        }
        return new(null, results, cost, requests);
    }

    decimal Estimate(TagDefinition definition, ModelReply proposal, string ocr)
    {
        var chars = TaggingPrompt.System([definition]).Length + TaggingPrompt.User(proposal, ocr).Length;
        return (chars / 3m * options.CurrentValue.Mistral.ChatInputPricePerMillionUsd
            + TagAnalyzer.TrialTokenLimit * options.CurrentValue.Mistral.ChatOutputPricePerMillionUsd) / Micro;
    }

    static string Ocr(Document document)
    {
        var pages = document.Pages.OrderBy(page => page.Number).Select(page =>
            page.Texts.FirstOrDefault(text => text.Engine == PageTextEngine.Mistral && text.Text.Length > 0)?.Text
            ?? page.Texts.FirstOrDefault(text => text.Engine == PageTextEngine.Embedded && text.Text.Length > 0)?.Text
            ?? page.Texts.FirstOrDefault(text => text.Engine == PageTextEngine.Tesseract && text.Text.Length > 0)?.Text ?? "")
            .Where(text => text.Length > 0).ToList();
        if (pages.Count > 0)
            return string.Join("\n\n", pages);
        if (document.SourceMetadataJson is not { } source)
            return "";
        return JsonSerializer.Deserialize<PaperlessDocument>(source)?.Content ?? "";
    }

    static ModelReply Proposal(Document document) => new(
        document.Title,
        document.DocumentDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        document.DocumentDate?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "",
        document.Correspondent?.Name,
        document.Correspondent?.Name ?? "",
        document.Type?.Name,
        document.Type?.Name ?? "",
        [], [], document.Summary, "", "", []);

    static HashSet<string> Words(string value) => Text.Words(value).Select(Text.Flat)
        .Where(word => word.Length >= 4).ToHashSet(StringComparer.Ordinal);

    static bool DefinitionsEqual(TagDefinition left, TagDefinition right) =>
        left.Name == right.Name && left.Rule == right.Rule && left.Exclusion == right.Exclusion
        && left.Reach == right.Reach
        && left.Subjects.Count == right.Subjects.Count
        && left.Subjects.Select(subject => (subject.Name, Terms: subject.Terms.ToArray()))
            .Zip(right.Subjects.Select(subject => (subject.Name, Terms: subject.Terms.ToArray())))
            .All(pair => pair.First.Name == pair.Second.Name && pair.First.Terms.SequenceEqual(pair.Second.Terms));

    sealed record Candidate(
        Guid Id,
        string Title,
        string Summary,
        DateOnly? Date,
        string Correspondent,
        string Type,
        string[] Tags,
        DateTimeOffset ReviewedAt);
}

internal sealed record TagTrialItem(
    Guid DocumentId,
    string Title,
    bool HasTag,
    string Ocr,
    ModelReply Proposal,
    decimal EstimateUsd);
