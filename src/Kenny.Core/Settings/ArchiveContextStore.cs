using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Kenny.Core.Tags;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Settings;

/// <summary>
/// Imports the OmNom archive context once, stores it in PostgreSQL and keeps the fixed document types and the custom
/// fields of the D2 vocabulary in step with it. Tags are Kenny's own (docs/design.md, "Tags"): no change
/// of the context adds or removes one.
/// Every later change is exported atomically to the configured <c>context.json</c> path.
/// </summary>
public sealed partial class ArchiveContextStore(
    IDbContextFactory<KennyDb> databases,
    IOptionsMonitor<KennyOptions> options,
    TimeProvider time,
    ILogger<ArchiveContextStore> logger) : IDisposable
{
    internal const string Key = "archive-context";

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Lock _lock = new();
    ArchiveContext? _context;
    SettingChange? _change;
    bool _initialized;
    bool _needsReinitialization;

    /// <summary>The context currently read by the review and AI services, or null before initialisation.</summary>
    public ArchiveContext? Current
    {
        get
        {
            lock (_lock)
                return _context;
        }
    }

    /// <summary>The context as editable JSON, or an empty string before initialisation.</summary>
    public string Json
    {
        get
        {
            lock (_lock)
                return _context?.Raw.ToJsonString(new() { WriteIndented = true }) ?? "";
        }
    }

    /// <summary>Who last changed the context in the UI and when.</summary>
    public SettingChange? Change
    {
        get
        {
            lock (_lock)
                return _change;
        }
    }

    /// <summary>Forgets the stored copy and its history, retaining the configured context until it is needed again.</summary>
    public void ForgetStoredContext()
    {
        lock (_lock)
        {
            _change = null;
            _initialized = false;
            _needsReinitialization = true;
        }
    }

    /// <summary>Restores configured vocabulary before new work after a data reset.</summary>
    public Task InitializeAfterResetAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_needsReinitialization)
                return Task.CompletedTask;
        }
        return InitializeAsync(cancellationToken);
    }

    /// <summary>
    /// Loads the context that a restore stored and exports it like any other change. The database is what counts, so a
    /// file that cannot be written is only logged.
    /// </summary>
    internal async Task ReloadAfterRestoreAsync(CancellationToken cancellationToken)
    {
        ForgetStoredContext();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var export = await ArchiveContextExport.WriteAsync(
                options.CurrentValue.Context.File, Json + Environment.NewLine, cancellationToken).ConfigureAwait(false);
            export.Commit();
        }
        catch (Exception e) when (e is ArchiveContextExportException or IOException or UnauthorizedAccessException)
        {
            LogRestoredNotExported(e.GetType().Name);
        }
    }

    /// <summary>Adds fields and document types that this Kenny expects but the restored vocabulary does not have.</summary>
    internal static async Task AddMissingVocabularyAsync(KennyDb db, ArchiveContext context, CancellationToken cancellationToken)
    {
        var fields = await db.Set<DocumentField>().Select(f => f.Name).ToHashSetAsync(StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        db.Set<DocumentField>().AddRange(context.CustomFields.Where(f => !fields.Contains(f.Name))
            .Select(f => new DocumentField { Name = f.Name, Kind = Kind(f.Kind) }));
        await AddMissingTypesAsync(db, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the database copy. Only an empty database imports the configured file; later external file changes are ignored.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (IsInitialized)
            return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsInitialized)
                return;
            await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(r => r.Key == Key, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                var path = options.CurrentValue.Context.File;
                var context = ArchiveContext.Load(path);
                var changed = time.GetUtcNow();
                await ImportAsync(db, context, changed, cancellationToken).ConfigureAwait(false);
                Set(context, new SettingChange("import", changed));
                LogImported(path);
            }
            else
            {
                var context = ArchiveContext.Parse(row.Json);
                Set(context, new SettingChange(row.ChangedBy, row.Changed));
                LogLoaded();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Validates, saves and exports one archive-context change. Failure leaves the database and current context unchanged.</summary>
    public async Task<SettingsSaveResult> SaveAsync(string json, string changedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArchiveContext context;
        try
        {
            context = ArchiveContext.Parse(json);
            if (context.CustomFields.Any(field => string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > 128))
                return new([SettingsProblem.ArchiveContextInvalid]);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        {
            LogInvalidInput(e.GetType().Name);
            return new([SettingsProblem.ArchiveContextInvalid]);
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await SyncVocabularyAsync(db, context, cancellationToken).ConfigureAwait(false))
                return new([SettingsProblem.ArchiveVocabularyInUse]);

            var changed = time.GetUtcNow();
            var row = await db.Settings.SingleAsync(r => r.Key == Key, cancellationToken).ConfigureAwait(false);
            row.Json = context.Raw.ToJsonString();
            row.ChangedBy = changedBy;
            row.Changed = changed;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            ArchiveContextExport? export;
            try
            {
                export = await ArchiveContextExport.WriteAsync(
                    options.CurrentValue.Context.File,
                    context.Raw.ToJsonString(new() { WriteIndented = true }) + Environment.NewLine,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ArchiveContextExportException e)
            {
                LogExportFailed(e.Path, e.Problem);
                return new([SettingsProblem.ArchiveExportNotWritable]);
            }

            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                export.Commit();
            }
            catch
            {
                await export.RollBackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            Set(context, new SettingChange(changedBy, changed));
            LogSaved();
            return SettingsSaveResult.Ok;
        }
        finally
        {
            _gate.Release();
        }
    }

    bool IsInitialized
    {
        get
        {
            lock (_lock)
                return _initialized;
        }
    }

    void Set(ArchiveContext context, SettingChange? change)
    {
        lock (_lock)
        {
            _context = context;
            _change = change;
            _initialized = true;
            _needsReinitialization = false;
        }
    }

    static async Task ImportAsync(KennyDb db, ArchiveContext context, DateTimeOffset changed, CancellationToken cancellationToken)
    {
        db.Settings.Add(new SettingRow
        {
            Key = Key,
            Json = context.Raw.ToJsonString(),
            ChangedBy = "import",
            Changed = changed,
        });
        if (!await SyncVocabularyAsync(db, context, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The archive context cannot remove vocabulary that an archive document still uses.");

        // A new archive gets its tags with its first administrator, whose language decides. This covers the case that the
        // administrator is there first.
        var administrator = await db.Accounts.AsNoTracking().Where(account => account.IsAdmin).OrderBy(account => account.Id)
            .Select(account => account.Language).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (administrator is not null)
            await DefaultTags.SeedAsync(db, administrator, changed, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    static async Task<bool> SyncVocabularyAsync(KennyDb db, ArchiveContext context, CancellationToken cancellationToken)
    {
        var desiredFields = context.CustomFields.ToDictionary(f => f.Name, f => Kind(f.Kind), StringComparer.Ordinal);
        var fields = await db.Set<DocumentField>().ToListAsync(cancellationToken).ConfigureAwait(false);
        var removeFields = fields.Where(f => !desiredFields.ContainsKey(f.Name)).ToList();
        var changedKinds = fields.Where(f => desiredFields.TryGetValue(f.Name, out var kind) && f.Kind != kind).ToList();
        if (removeFields.Count + changedKinds.Count > 0)
        {
            var ids = removeFields.Concat(changedKinds).Select(f => f.Id).Distinct().ToArray();
            if (await db.Set<DocumentFieldValue>().AnyAsync(v => ids.Contains(v.FieldId), cancellationToken).ConfigureAwait(false))
                return false;
            db.Set<DocumentField>().RemoveRange(removeFields);
            foreach (var field in changedKinds)
                field.Kind = desiredFields[field.Name];
        }
        var existingFields = fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        db.Set<DocumentField>().AddRange(desiredFields
            .Where(f => !existingFields.Contains(f.Key))
            .Select(f => new DocumentField { Name = f.Key, Kind = f.Value }));

        await AddMissingTypesAsync(db, cancellationToken).ConfigureAwait(false);
        return true;
    }

    static async Task AddMissingTypesAsync(KennyDb db, CancellationToken cancellationToken)
    {
        var existingTypes = await db.Set<DocumentType>().Select(t => t.Name).ToHashSetAsync(StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        db.Set<DocumentType>().AddRange(DocumentTypes.All
            .Where(n => !existingTypes.Contains(n))
            .Select(n => new DocumentType { Name = n }));
    }

    static DocumentFieldKind Kind(string type) => type switch
    {
        "Geldbetrag" => DocumentFieldKind.Money,
        "Datum" => DocumentFieldKind.Date,
        _ => DocumentFieldKind.Text,
    };

    public void Dispose() => _gate.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive context imported once from {Path}")]
    partial void LogImported(string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive context loaded from PostgreSQL")]
    partial void LogLoaded();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive context was not saved: invalid JSON ({Error})")]
    partial void LogInvalidInput(string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive context export to {Path} failed ({Problem}); the database change was rolled back")]
    partial void LogExportFailed(string path, ArchiveContextExportProblem problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The restored archive context was not written to its file ({ErrorType})")]
    partial void LogRestoredNotExported(string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive context changed and exported")]
    partial void LogSaved();
}
