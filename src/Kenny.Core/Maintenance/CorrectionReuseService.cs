using System.Data;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Maintenance;

/// <summary>Retrieves accepted examples and explicit rules only from the caller's accessible archive.</summary>
public sealed class CorrectionReuseService(IDbContextFactory<KennyDb> databases, TimeProvider time)
{
    const int DefaultExamples = 5;
    const int DefaultRules = 10;

    /// <summary>Returns relevant correction support under the same D2 access policy as archive reads.</summary>
    public async Task<CorrectionProposalSupport> GetAsync(
        SignedInUser? caller,
        string ocrText,
        CancellationToken cancellationToken,
        int exampleLimit = DefaultExamples,
        int ruleLimit = DefaultRules)
    {
        ArgumentNullException.ThrowIfNull(ocrText);
        ValidateLimits(exampleLimit, ruleLimit);
        if (caller is null)
            return CorrectionProposalSupport.Empty;

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var support = await RetrieveAsync(db, caller, ocrText, exampleLimit, ruleLimit, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return support;
    }

    /// <summary>
    /// Returns support for a processing job using its stored owner account. The owner and account must still be enabled.
    /// </summary>
    public async Task<CorrectionProposalSupport> GetForJobAsync(
        string jobId,
        string ocrText,
        CancellationToken cancellationToken,
        int exampleLimit = DefaultExamples,
        int ruleLimit = DefaultRules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(ocrText);
        ValidateLimits(exampleLimit, ruleLimit);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var username = await db.Jobs.AsNoTracking().Where(j => j.Id == jobId)
            .Select(j => j.User).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (username is null)
            return CorrectionProposalSupport.Empty;
        var normalizedUsername = username.ToUpperInvariant();
        var account = await db.Accounts.AsNoTracking().Where(a => a.NormalizedUsername == normalizedUsername)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.Disabled)
            return CorrectionProposalSupport.Empty;
        var caller = new SignedInUser(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);
        var support = await RetrieveAsync(db, caller, ocrText, exampleLimit, ruleLimit, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return support;
    }

    /// <summary>Returns support using the owner account of a background source-import task.</summary>
    public async Task<CorrectionProposalSupport> GetForOwnerAsync(
        int ownerId, string ocrText, CancellationToken cancellationToken,
        int exampleLimit = DefaultExamples, int ruleLimit = DefaultRules)
    {
        ArgumentNullException.ThrowIfNull(ocrText);
        ValidateLimits(exampleLimit, ruleLimit);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var account = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == ownerId && !a.Disabled,
            cancellationToken).ConfigureAwait(false);
        if (account is null)
            return CorrectionProposalSupport.Empty;
        var caller = new SignedInUser(
            account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);
        var support = await RetrieveAsync(db, caller, ocrText, exampleLimit, ruleLimit, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return support;
    }

    /// <summary>Saves a structured explicit rule for the current account; admin status grants no ownership bypass.</summary>
    public async Task<CorrectionRuleResult> SaveRuleAsync(
        CorrectionRuleDraft draft,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (caller is null)
            return new(CorrectionRuleResultStatus.NotFound);
        var match = Text.Clean(draft.Match);
        var replacement = Text.Clean(draft.Replacement);
        var reason = Text.Clean(draft.Reason);
        var targetName = Text.Clean(draft.TargetName);
        if (match.Length == 0 || match.Length > 256 || replacement.Length == 0 || replacement.Length > 256
            || reason.Length > 256 || !Enum.IsDefined(draft.Target)
            || draft.Target == CorrectionRuleTarget.CustomField && targetName.Length == 0
            || draft.Target != CorrectionRuleTarget.CustomField && targetName.Length > 0
            || targetName.Length > 128)
            return new(CorrectionRuleResultStatus.Invalid);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var current = await db.Accounts.AsNoTracking()
            .AnyAsync(a => a.Id == caller.Id && !a.Disabled && a.SecurityStamp == caller.SecurityStamp, cancellationToken)
            .ConfigureAwait(false);
        if (!current)
            return new(CorrectionRuleResultStatus.NotFound);
        var rule = new CorrectionRule
        {
            OwnerId = caller.Id,
            HouseholdVisible = draft.HouseholdVisible,
            Target = draft.Target,
            TargetName = targetName,
            Match = match,
            Replacement = replacement,
            Reason = reason.Length == 0 ? null : reason,
            CreatedAt = time.GetUtcNow(),
        };
        db.Add(rule);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new(CorrectionRuleResultStatus.Saved, rule.Id);
    }

    static async Task<CorrectionProposalSupport> RetrieveAsync(
        KennyDb db,
        SignedInUser caller,
        string ocrText,
        int exampleLimit,
        int ruleLimit,
        CancellationToken cancellationToken)
    {
        var words = Words(ocrText);
        if (words.Count == 0)
            return CorrectionProposalSupport.Empty;
        var examples = await DocumentReader.VisibleTo(db, caller).AsNoTracking()
            .SelectMany(document => document.Corrections.Select(correction => new CorrectionRow(
                correction.Id, document.Id, correction.Revision, correction.ReviewedAt,
                correction.BeforeJson, correction.AfterJson)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var rankedExamples = examples
            .Select(row => (Row: row, Before: DocumentMetadataSnapshot.FromJson(row.BeforeJson),
                After: DocumentMetadataSnapshot.FromJson(row.AfterJson)))
            .Select(candidate => (candidate.Row, candidate.Before, candidate.After,
                Score: RelevantWords(words, SnapshotText(candidate.Before), SnapshotText(candidate.After))))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Row.ReviewedAt)
            .ThenBy(candidate => candidate.Row.CorrectionId)
            .Take(exampleLimit)
            .Select(candidate => new CorrectionExample(candidate.Row.CorrectionId, candidate.Row.DocumentId,
                candidate.Row.Revision, candidate.Row.ReviewedAt, candidate.Before, candidate.After))
            .ToList();
        var rules = await db.Set<CorrectionRule>().AsNoTracking()
            .Where(rule => (rule.OwnerId == caller.Id || rule.HouseholdVisible)
                && db.Accounts.Any(account => account.Id == caller.Id && !account.Disabled
                    && account.SecurityStamp == caller.SecurityStamp))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var rankedRules = rules
            .Select(rule => (Rule: rule, Score: RelevantWords(words, rule.Match, rule.Replacement)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Rule.CreatedAt)
            .ThenBy(candidate => candidate.Rule.Id)
            .Take(ruleLimit)
            .Select(candidate => new ExplicitCorrectionRule(
                candidate.Rule.Id, candidate.Rule.Target, candidate.Rule.TargetName,
                candidate.Rule.Match, candidate.Rule.Replacement, candidate.Rule.Reason))
            .ToList();
        return new(rankedExamples, rankedRules);
    }

    static HashSet<string> Words(string value) =>
        Text.Words(value).Select(Text.Flat).Where(word => word.Length >= 3).ToHashSet(StringComparer.Ordinal);

    static int RelevantWords(HashSet<string> ocrWords, params string[] values)
    {
        var correctionWords = values.SelectMany(Text.Words).Select(Text.Flat)
            .Where(word => word.Length >= 3).ToHashSet(StringComparer.Ordinal);
        return correctionWords.Count(ocrWords.Contains);
    }

    static string SnapshotText(DocumentMetadataSnapshot snapshot) =>
        string.Join(' ', new[]
        {
            snapshot.Title,
            snapshot.Summary,
            snapshot.DocumentDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "",
            snapshot.Correspondent ?? "",
            snapshot.Type ?? "",
            string.Join(' ', snapshot.Tags),
            string.Join(' ', snapshot.Fields.Select(field => field.Name + " " + field.Value)),
        });

    static void ValidateLimits(int exampleLimit, int ruleLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(exampleLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(exampleLimit, 20);
        ArgumentOutOfRangeException.ThrowIfNegative(ruleLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ruleLimit, 40);
    }

    sealed record CorrectionRow(
        Guid CorrectionId,
        Guid DocumentId,
        int Revision,
        DateTimeOffset ReviewedAt,
        string BeforeJson,
        string AfterJson);
}
