using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Tags;

/// <summary>
/// Finds tags carried by a bounded set of similar accepted documents visible to a processing job's owner. It reads
/// metadata and typed field identities, never sends page text to the provider or returns it to the browser.
/// </summary>
public sealed class TagPrecedentService(IDbContextFactory<KennyDb> databases)
{
    const int CandidateLimit = 1000;
    const int ResultLimit = 8;

    public async Task<TagPrecedentResult> GetForJobAsync(
        string jobId,
        string ocrText,
        ModelReply proposal,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(ocrText);
        ArgumentNullException.ThrowIfNull(proposal);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var job = await db.Jobs.AsNoTracking().Where(job => job.Id == jobId)
            .Select(job => new { job.User, job.Created }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (job is null)
            return TagPrecedentResult.Empty;
        var normalizedUsername = job.User.ToUpperInvariant();
        var account = await db.Accounts.AsNoTracking().Where(a => a.NormalizedUsername == normalizedUsername)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.Disabled)
            return TagPrecedentResult.Empty;
        var caller = new SignedInUser(account.Id, account.Username, account.DisplayName, account.IsAdmin,
            account.SecurityStamp, account.Language);
        var rows = await DocumentReader.VisibleTo(db, caller).AsNoTracking()
            .Where(document => document.FiledAt != null && document.FiledAt <= job.Created)
            .OrderByDescending(document => document.FiledAt)
            .Take(CandidateLimit)
            .Select(document => new Row(
                document.Id,
                document.FiledAt,
                document.Title,
                document.Summary,
                document.Correspondent == null ? "" : document.Correspondent.Name,
                document.Type == null ? "" : document.Type.Name,
                document.Tags.Select(tag => tag.Name).ToArray(),
                document.Fields.Where(field => field.Text != null)
                    .Select(field => new FieldIdentity(field.Field.Name, field.Text!)).ToArray()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
            return TagPrecedentResult.Empty;

        var sourceWords = Words(proposal.Title + " " + proposal.Summary + " " + ocrText);
        var correspondent = Text.Norm(proposal.Correspondent);
        var identities = proposal.Fields.Where(field => field.ValueForComparison is not null && IsIdentifier(field.Name))
            .Select(field => new FieldIdentity(field.Name, field.ValueForComparison!)).ToList();
        var ranked = rows.Select(row =>
            {
                var overlap = Words(row.Title + " " + row.Summary + " " + row.Correspondent).Count(sourceWords.Contains);
                var exact = row.Fields.Count(field => identities.Any(identity =>
                    identity.Name.Equals(field.Name, StringComparison.Ordinal)
                    && Text.Norm(identity.Value) == Text.Norm(field.Value)));
                var sameParty = correspondent.Length > 0 && Text.Norm(row.Correspondent) == correspondent;
                var score = exact * 100 + (sameParty ? 40 : 0) + overlap;
                return new { Row = row, Exact = exact, SameParty = sameParty, Overlap = overlap, Score = score };
            })
            .Where(candidate => candidate.Exact > 0 || candidate.SameParty || candidate.Overlap >= 2)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Row.FiledAt)
            .ThenBy(candidate => candidate.Row.Id)
            .Take(ResultLimit)
            .ToList();
        return new(ranked.SelectMany(candidate => candidate.Row.Tags).ToHashSet(StringComparer.Ordinal));
    }

    static HashSet<string> Words(string value) => Text.Words(value).Select(Text.Flat)
        .Where(word => word.Length >= 4).ToHashSet(StringComparer.Ordinal);

    static bool IsIdentifier(string name) =>
        Text.Norm(name).EndsWith("nummer", StringComparison.Ordinal) || Text.Norm(name).Contains("versich", StringComparison.Ordinal);

    sealed record Row(
        Guid Id,
        DateTimeOffset? FiledAt,
        string Title,
        string Summary,
        string Correspondent,
        string Type,
        string[] Tags,
        FieldIdentity[] Fields);

    sealed record FieldIdentity(string Name, string Value);
}
