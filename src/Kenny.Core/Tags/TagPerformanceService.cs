using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Tags;

/// <summary>
/// Derives tag outcomes from each visible accepted review's proposal evidence and final tags. It stores no parallel history:
/// a definition change starts a fresh record by using the definition's stored change time as its lower bound.
/// </summary>
public sealed class TagPerformanceService(IDbContextFactory<KennyDb> databases)
{
    public const int RecentReviewLimit = 100;
    public const int DisagreementLimit = 20;
    public const int MinimumPrefillProposals = 10;
    public const decimal MaximumRemovalRate = 0.25m;

    /// <summary>Returns metrics and disagreements for the current definition, or an empty report without a valid caller.</summary>
    public async Task<IReadOnlyList<TagTrackRecord>> ListAsync(
        SignedInUser? caller,
        IReadOnlyList<TagRecord> tags,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (caller is null || tags.Count == 0)
            return [];
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var reviews = await LatestReviewsAsync(db, caller, cancellationToken).ConfigureAwait(false);
        return tags.Select(tag => Track(tag, reviews)).ToList();
    }

    /// <summary>Applies the caller-visible demotion to the catalog, without changing the stored tag mode.</summary>
    public async Task<TagCatalog> ApplyAsync(
        SignedInUser? caller,
        IReadOnlyList<TagRecord> tags,
        CancellationToken cancellationToken)
    {
        if (caller is null || tags.Count == 0)
            return new(tags.Select(tag => tag.Definition));
        var tracks = (await ListAsync(caller, tags, cancellationToken).ConfigureAwait(false)).ToDictionary(track => track.TagId);
        return new(tags.Select(tag => tracks.TryGetValue(tag.Id, out var track) && track.Demoted
            ? tag.Definition with { Mode = TagMode.Suggest }
            : tag.Definition));
    }

    static async Task<IReadOnlyList<Review>> LatestReviewsAsync(
        KennyDb db,
        SignedInUser caller,
        CancellationToken cancellationToken)
    {
        return await DocumentReader.VisibleTo(db, caller).AsNoTracking()
            .Where(document => document.ReviewedAt != null && document.Jobs.Any())
            .OrderByDescending(document => document.ReviewedAt)
            .ThenBy(document => document.Id)
            .Take(RecentReviewLimit)
            .Select(document => new Review(
                document.Id,
                document.Title,
                document.ReviewedAt!.Value,
                document.Tags.Select(tag => tag.Name).ToArray(),
                document.ReviewEvidence
                    .Where(evidence => evidence.Target == TargetKind.Tag)
                    .Select(evidence => new Proposal(evidence.Value, evidence.Grade))
                    .ToArray()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    static TagTrackRecord Track(TagRecord tag, IReadOnlyList<Review> reviews)
    {
        var prefillKept = 0;
        var prefillRemoved = 0;
        var suggestKept = 0;
        var suggestRemoved = 0;
        var handAdded = 0;
        var disagreements = new List<TagTrackDisagreement>();
        foreach (var review in reviews.Where(review => review.ReviewedAt >= tag.DefinitionChanged))
        {
            var proposal = review.Proposals.FirstOrDefault(proposal => Matches(tag.Definition, proposal.Name));
            var present = review.Tags.Any(name => Matches(tag.Definition, name));
            if (proposal is not null)
            {
                if (proposal.Grade == ValueGrade.HeldBack || proposal.Grade == ValueGrade.Manual)
                {
                    if (proposal.Grade == ValueGrade.HeldBack)
                    {
                        if (present)
                            suggestKept++;
                        else
                        {
                            suggestRemoved++;
                            if (disagreements.Count < DisagreementLimit)
                                disagreements.Add(new(review.DocumentId, review.Title, review.ReviewedAt, TagTrackOutcome.Removed));
                        }
                    }
                }
                else
                {
                    if (present)
                        prefillKept++;
                    else
                    {
                        prefillRemoved++;
                        if (disagreements.Count < DisagreementLimit)
                            disagreements.Add(new(review.DocumentId, review.Title, review.ReviewedAt, TagTrackOutcome.Removed));
                    }
                }
            }
            else if (present)
            {
                handAdded++;
                if (disagreements.Count < DisagreementLimit)
                    disagreements.Add(new(review.DocumentId, review.Title, review.ReviewedAt, TagTrackOutcome.AddedByHand));
            }
        }

        var prefill = prefillKept + prefillRemoved;
        var rate = prefill == 0 ? null : (decimal?)prefillRemoved / prefill;
        var demoted = tag.Definition.Mode == TagMode.Prefill
            && prefill >= MinimumPrefillProposals
            && rate >= MaximumRemovalRate;
        return new(
            tag.Id, tag.Definition.Name, tag.Definition.Mode,
            demoted ? TagMode.Suggest : tag.Definition.Mode,
            prefillKept, prefillRemoved, suggestKept, suggestRemoved, handAdded,
            demoted, rate, disagreements);
    }

    sealed record Review(Guid DocumentId, string Title, DateTimeOffset ReviewedAt, string[] Tags, Proposal[] Proposals);
    sealed record Proposal(string Name, ValueGrade Grade);

    static bool Matches(TagDefinition definition, string name) =>
        name == definition.Name || definition.MatchesYear(name);
}
