using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kenny.Core.Tags;

/// <summary>
/// The tags and their definitions in PostgreSQL (docs/design.md, "Tags"). They are Kenny's own: a new
/// archive starts with <see cref="DefaultTags"/>, and OmNom's <c>tagregeln</c> is read only when the user imports it.
/// </summary>
public sealed class TagStore(
    IDbContextFactory<KennyDb> databases,
    ArchiveContextProvider contexts,
    ArchiveContextStore archive,
    TagPerformanceService performance,
    TimeProvider time)
{
    public const int MaxNameLength = 128;
    public const int MaxRuleLength = 2000;
    public const int MaxSubjects = 40;
    public const int MaxTerms = 40;

    // Marks an archive whose context names have become tags, so that a removed one stays removed.
    /// <summary>The settings row that says that the tags of the archive context were added, so that a removed one stays removed.</summary>
    internal const string ContextTagsKey = "context-entity-tags";

    /// <summary>The definitions for the metadata request and the review checks, ordered by name.</summary>
    public async Task<TagCatalog> CatalogAsync(CancellationToken cancellationToken)
    {
        // Until the archive context is in PostgreSQL (tests, standalone services) the rules of the configured
        // file stand in for the stored tags, as the file does in ArchiveContextProvider.
        if (!contexts.Stored)
            return contexts.Get() is { } context ? TagCatalog.FromContext(context) : TagCatalog.Empty;
        return new TagCatalog((await ListAsync(cancellationToken).ConfigureAwait(false)).Select(tag => tag.Definition));
    }

    /// <summary>The job owner's visible track record determines whether a prefill rule is temporarily demoted.</summary>
    public async Task<TagCatalog> CatalogForJobAsync(string jobId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (!contexts.Stored)
            return await CatalogAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var username = await db.Jobs.AsNoTracking().Where(job => job.Id == jobId)
            .Select(job => job.User).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (username is null)
            return await CatalogAsync(cancellationToken).ConfigureAwait(false);
        var normalizedUsername = username.ToUpperInvariant();
        var owner = await db.Accounts.AsNoTracking()
            .Where(account => account.NormalizedUsername == normalizedUsername)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (owner is null || owner.Disabled)
            return TagCatalog.Empty;
        var caller = new SignedInUser(owner.Id, owner.Username, owner.DisplayName, owner.IsAdmin,
            owner.SecurityStamp, owner.Language);
        return await performance.ApplyAsync(caller, await ListAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The tags a person can assign. A yearly definition stands for its years and is not one of them.</summary>
    public async Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken)
    {
        IEnumerable<string> names;
        if (contexts.Stored)
        {
            await EnsureContextTagsAsync(cancellationToken).ConfigureAwait(false);
            await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            names = await db.Set<DocumentTag>().AsNoTracking().Select(tag => tag.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            names = (await CatalogAsync(cancellationToken).ConfigureAwait(false)).Definitions.Select(d => d.Name);
        }
        return names.Where(name => !name.Contains(TagDefinition.YearPlaceholder, StringComparison.Ordinal)).ToList();
    }

    /// <summary>Every tag with its definition, ordered by name.</summary>
    public async Task<IReadOnlyList<TagRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await EnsureContextTagsAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var tags = await db.Set<DocumentTag>().AsNoTracking().Include(tag => tag.Subjects)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return tags.OrderBy(tag => tag.Name, StringComparer.Ordinal).Select(Record).ToList();
    }

    /// <summary>Accepted-review outcomes visible to the caller, including any effective demotion.</summary>
    public async Task<IReadOnlyList<TagTrackRecord>> TracksAsync(
        SignedInUser? caller,
        CancellationToken cancellationToken) =>
        await performance.ListAsync(caller, await ListAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Adds a tag or changes the one that was loaded. A problem leaves the stored tags unchanged.</summary>
    public async Task<TagSaveResult> SaveAsync(TagDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var definition = Normalize(draft.Definition);
        if (ValidationProblem(definition) is { } problem)
            return new(problem);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        DocumentTag tag;
        if (draft.Id is { } id)
        {
            var found = await LockAsync(db, id, cancellationToken).ConfigureAwait(false);
            if (found is null)
                return new(TagProblem.NotFound);
            if (Record(found).Snapshot != draft.Snapshot)
                return new(TagProblem.Changed);
            tag = found;
            db.RemoveRange(tag.Subjects);
            tag.Subjects.Clear();
        }
        else
        {
            tag = new DocumentTag { Name = definition.Name, DefinitionChanged = time.GetUtcNow() };
            db.Add(tag);
        }
        if (await db.Set<DocumentTag>().AnyAsync(other => other.Name == definition.Name && other.Id != tag.Id, cancellationToken)
            .ConfigureAwait(false))
            return new(TagProblem.NameTaken);

        var previousDefinition = Record(tag).Definition;
        var definitionChanged = previousDefinition.Name != definition.Name
            || previousDefinition.Rule != definition.Rule
            || previousDefinition.Exclusion != definition.Exclusion
            || previousDefinition.Reach != definition.Reach
            || !SubjectsEqual(previousDefinition.Subjects, definition.Subjects);
        tag.Name = definition.Name;
        tag.Rule = definition.Rule;
        tag.Exclusion = definition.Exclusion;
        tag.Reach = definition.Reach;
        tag.Mode = definition.Mode;
        if (definitionChanged)
            tag.DefinitionChanged = time.GetUtcNow();
        for (var position = 0; position < definition.Subjects.Count; position++)
        {
            var subject = definition.Subjects[position];
            tag.Subjects.Add(new DocumentTagSubject { Position = position, Name = subject.Name, Terms = [.. subject.Terms] });
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new(TagProblem.NameTaken);
        }
        return new(null, tag.Id);
    }

    /// <summary>How many rules of the archive context have no tag yet.</summary>
    public async Task<int> ImportableAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return (await MissingAsync(db, cancellationToken).ConfigureAwait(false)).Missing.Count;
    }

    /// <summary>Adds a tag for each rule of the archive context (<c>tagregeln</c>). A tag that exists keeps its definition.</summary>
    public async Task<TagImportResult> ImportContextRulesAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Someone may add a tag of the same name meanwhile; readers are not held up.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE document_tags IN SHARE ROW EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
        var (missing, existing) = await MissingAsync(db, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        db.Set<DocumentTag>().AddRange(missing.Select(definition => DefaultTags.Row(definition, now)));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(missing.Count, existing);
    }

    async Task<(List<TagDefinition> Missing, int Existing)> MissingAsync(KennyDb db, CancellationToken cancellationToken)
    {
        if (contexts.Get() is not { } context)
            return ([], 0);
        var rules = TagCatalog.FromContext(context).Definitions.Select(Normalize)
            .Where(definition => ValidationProblem(definition) is null)
            .DistinctBy(definition => definition.Name, StringComparer.Ordinal).ToList();
        var names = await db.Set<DocumentTag>().Select(tag => tag.Name)
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var missing = rules.Where(definition => !names.Contains(definition.Name)).ToList();
        return (missing, rules.Count - missing.Count);
    }

    /// <summary>Removes a tag that no document carries.</summary>
    public async Task<TagSaveResult> RemoveAsync(int id, string snapshot, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tag = await LockAsync(db, id, cancellationToken).ConfigureAwait(false);
        if (tag is null)
            return new(TagProblem.NotFound);
        if (Record(tag).Snapshot != snapshot)
            return new(TagProblem.Changed);
        // Removing the row would silently take the tag off every document that carries it.
        if (await db.Documents.AnyAsync(document => document.Tags.Any(t => t.Id == id), cancellationToken).ConfigureAwait(false))
            return new(TagProblem.InUse);
        db.Remove(tag);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(null, id);
    }

    /// <summary>The cleaned definition as it is stored: no empty subjects or terms, and the fixed mode of a status tag.</summary>
    public static TagDefinition Normalize(TagDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var name = Text.Clean(definition.Name);
        var subjects = definition.Subjects
            .Select(subject => new TagSubject(
                Text.Clean(subject.Name),
                subject.Terms.Select(Text.Clean).Where(term => term.Length > 0).Distinct(StringComparer.Ordinal).ToList()))
            .Where(subject => subject.Name.Length > 0 || subject.Terms.Count > 0)
            .ToList();
        return new TagDefinition(name)
        {
            Rule = Text.Clean(definition.Rule),
            Exclusion = Text.Clean(definition.Exclusion),
            // Reach only means something for subjects.
            Reach = subjects.Count == 0 ? TagReach.Direct : definition.Reach,
            Mode = TagDefinition.StatusTags.Contains(name) ? TagMode.Manual : definition.Mode,
            Subjects = subjects,
        };
    }

    internal static TagProblem? ValidationProblem(TagDefinition definition)
    {
        if (definition.Name.Length == 0)
            return TagProblem.NameMissing;
        if (definition.Name.Length > MaxNameLength)
            return TagProblem.NameTooLong;
        if (definition.Rule.Length > MaxRuleLength || definition.Exclusion.Length > MaxRuleLength)
            return TagProblem.RuleTooLong;
        if (!Enum.IsDefined(definition.Reach) || !Enum.IsDefined(definition.Mode))
            throw new ArgumentOutOfRangeException(nameof(definition), "Unknown tag reach or mode.");
        var subjects = definition.Subjects;
        // Subject names are the keys of the tag's entry in the metadata request, so they must differ.
        if (subjects.Count > MaxSubjects
            || subjects.Any(s => s.Name.Length is 0 or > MaxNameLength || s.Terms.Count > MaxTerms || s.Terms.Any(t => t.Length > MaxNameLength))
            || subjects.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() != subjects.Count)
            return TagProblem.SubjectInvalid;
        return null;
    }

    // Once per archive, and only after the first administrator: any tag before that would keep the default tags out.
    async Task EnsureContextTagsAsync(CancellationToken cancellationToken)
    {
        // A wipe forgets the stored context until it is needed again.
        await archive.InitializeAfterResetAsync(cancellationToken).ConfigureAwait(false);
        if (!contexts.Stored || contexts.Get() is not { } context)
            return;
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Settings.AnyAsync(row => row.Key == ContextTagsKey, cancellationToken).ConfigureAwait(false)
            || !await db.Accounts.AnyAsync(account => account.IsAdmin, cancellationToken).ConfigureAwait(false))
            return;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE document_tags IN SHARE ROW EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
        if (await db.Settings.AnyAsync(row => row.Key == ContextTagsKey, cancellationToken).ConfigureAwait(false))
            return;
        var existing = await db.Set<DocumentTag>().Include(tag => tag.Subjects)
            .ToDictionaryAsync(tag => tag.Name, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        foreach (var definition in ContextTags.For(context).Where(definition => ValidationProblem(definition) is null))
        {
            if (!existing.TryGetValue(definition.Name, out var tag))
            {
                tag = DefaultTags.Row(definition, now);
                existing.Add(tag.Name, tag);
                db.Add(tag);
            }
            // A tag someone has already defined stays as it is; a bare name, for example from an import, gets the definition.
            else if (tag is { Rule: "", Exclusion: "", Mode: TagMode.Prefill, Subjects.Count: 0 })
            {
                tag.Rule = definition.Rule;
                tag.Mode = definition.Mode;
                tag.DefinitionChanged = now;
            }
            else
            {
                continue;
            }
            foreach (var (subject, position) in definition.Subjects.Select((subject, position) => (subject, position)))
                tag.Subjects.Add(new DocumentTagSubject { Position = position, Name = subject.Name, Terms = [.. subject.Terms] });
        }
        db.Settings.Add(new SettingRow { Key = ContextTagsKey, Json = "{}", ChangedBy = "import", Changed = now });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // The row lock makes a concurrent edit wait, and keeps a document from taking the tag while it is being removed.
    static async Task<DocumentTag?> LockAsync(KennyDb db, int id, CancellationToken cancellationToken)
    {
        var tag = await db.Set<DocumentTag>().FromSql($"SELECT * FROM document_tags WHERE id = {id} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (tag is not null)
            await db.Entry(tag).Collection(t => t.Subjects).LoadAsync(cancellationToken).ConfigureAwait(false);
        return tag;
    }

    static TagRecord Record(DocumentTag tag)
    {
        var definition = new TagDefinition(tag.Name)
        {
            Rule = tag.Rule,
            Exclusion = tag.Exclusion,
            Reach = tag.Reach,
            // A status tag created outside the settings page, for example in a review, is manual all the same.
            Mode = TagDefinition.StatusTags.Contains(tag.Name) ? TagMode.Manual : tag.Mode,
            Subjects = tag.Subjects.OrderBy(s => s.Position).Select(s => new TagSubject(s.Name, s.Terms)).ToList(),
        };
        var snapshot = JsonSerializer.Serialize(new object[]
        {
            definition.Name, definition.Rule, definition.Exclusion, definition.Reach, definition.Mode,
            definition.Subjects.Select(s => new object[] { s.Name, s.Terms }), tag.DefinitionChanged,
        });
        return new TagRecord(tag.Id, definition, tag.DefinitionChanged, snapshot);
    }

    static bool SubjectsEqual(IReadOnlyList<TagSubject> left, IReadOnlyList<TagSubject> right) =>
        left.Count == right.Count
        && left.Select(subject => (subject.Name, Terms: subject.Terms.ToArray()))
            .Zip(right.Select(subject => (subject.Name, Terms: subject.Terms.ToArray())))
            .All(pair => pair.First.Name == pair.Second.Name && pair.First.Terms.SequenceEqual(pair.Second.Terms));
}
