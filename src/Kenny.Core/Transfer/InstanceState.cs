using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Maintenance;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Transfer;

/// <summary>
/// Decides whether this Kenny is still fresh. Accounts, settings, the archive context with its fields and document
/// types, the untouched tags that Kenny adds itself and what merely opening the pages stores do not count: a new
/// installation has them.
/// </summary>
internal static class InstanceState
{
    public static async Task<List<RestoreBlocker>> FindContentAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var found = new List<RestoreBlocker>();
        async Task CountAsync<T>(RestoreBlockerKind kind, IQueryable<T> rows)
        {
            if (await rows.LongCountAsync(cancellationToken).ConfigureAwait(false) is > 0 and var count)
                found.Add(new(kind, count));
        }

        await CountAsync(RestoreBlockerKind.Documents, db.Documents).ConfigureAwait(false);
        await CountAsync(RestoreBlockerKind.Jobs, db.Jobs).ConfigureAwait(false);
        await CountAsync(RestoreBlockerKind.Correspondents, db.Set<Correspondent>()).ConfigureAwait(false);
        var tags = await db.Set<DocumentTag>().AsNoTracking().Include(t => t.Subjects).ToListAsync(cancellationToken).ConfigureAwait(false);
        var own = await OwnTagsAsync(db, cancellationToken).ConfigureAwait(false);
        if (tags.Count(tag => !own.Any(o => IsUntouched(tag, o))) is > 0 and var changed)
            found.Add(new(RestoreBlockerKind.Tags, changed));
        await CountAsync(RestoreBlockerKind.CorrectionRules, db.CorrectionRules).ConfigureAwait(false);
        await CountAsync(RestoreBlockerKind.DeletedDocuments, db.DeletedDocumentSources).ConfigureAwait(false);
        await CountAsync(RestoreBlockerKind.PaperlessImports, db.PaperlessImportJobs).ConfigureAwait(false);
        await CountAsync(RestoreBlockerKind.MaintenanceReviews, db.Set<MaintenanceSessionItem>()).ConfigureAwait(false);
        await CountAsync(RestoreBlockerKind.AiHistory, db.AiTaskRuns.Select(r => r.Id).Concat(db.Costs.Select(c => c.Id))).ConfigureAwait(false);
        return found;
    }

    static async Task<List<TagDefinition>> OwnTagsAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var context = await db.Settings.AsNoTracking().Where(r => r.Key == ArchiveContextStore.Key).Select(r => r.Json)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return [.. DefaultTags.For(UiLanguage.English), .. DefaultTags.For(UiLanguage.German),
            .. context is null ? [] : ContextTags.For(ArchiveContext.Parse(context))];
    }

    static bool IsUntouched(DocumentTag tag, TagDefinition own) =>
        own.Name == tag.Name && own.Rule == tag.Rule && own.Exclusion == tag.Exclusion && own.Mode == tag.Mode && own.Reach == tag.Reach
        && own.Subjects.Count == tag.Subjects.Count
        && own.Subjects.Zip(tag.Subjects.OrderBy(s => s.Position), (a, b) => a.Name == b.Name && a.Terms.SequenceEqual(b.Terms)).All(same => same);
}
