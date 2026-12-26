using System.Text.Json;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Kenny.Core.Settings;

/// <summary>
/// Reads and saves the settings changed in the UI (docs/design.md, "Settings"). Holds them in memory after the first read
/// and signals every save through <see cref="GetChangeToken"/>, so the options are rebuilt without a restart.
/// </summary>
public sealed partial class SettingsStore(IDbContextFactory<KennyDb> databases, TimeProvider time, ILogger<SettingsStore> logger) : IDisposable
{
    internal const string GeneralKey = "general";
    internal const string ScannersKey = "scanners";

    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    readonly Lock _lock = new();
    // Orders saves, so the cached rows and the change token follow the order of the writes.
    readonly SemaphoreSlim _write = new(1, 1);
    Dictionary<string, SettingRow>? _rows;
    CancellationTokenSource _changed = new();

    /// <summary>The general settings; values not set here come from the configuration files.</summary>
    public GeneralSettings General => Read<GeneralSettings>(GeneralKey) ?? new();

    /// <summary>Who changed the general settings last, or null when they were never changed in the UI.</summary>
    public SettingChange? GeneralChange => Change(GeneralKey);

    /// <summary>The saved complete scanner list, or null until the list is first changed in settings.</summary>
    public List<ScannerOptions>? Scanners => Read<ScannerSection>(ScannersKey)?.Scanners;

    internal Guid? ScannerRevision => Read<ScannerSection>(ScannersKey)?.Revision;

    /// <summary>Fires once after the next save.</summary>
    public IChangeToken GetChangeToken()
    {
        lock (_lock)
            return new CancellationChangeToken(_changed.Token);
    }

    public Task SaveGeneralAsync(GeneralSettings settings, string changedBy, CancellationToken cancellationToken) =>
        SaveAsync(GeneralKey, settings, changedBy, cancellationToken);

    /// <summary>Discards cached settings and notifies options after the database has been reset.</summary>
    public async Task ReloadAfterResetAsync(CancellationToken cancellationToken)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancellationTokenSource changed;
            lock (_lock)
            {
                _rows = null;
                changed = _changed;
                _changed = new CancellationTokenSource();
            }
            await changed.CancelAsync().ConfigureAwait(false);
            changed.Dispose();
        }
        finally
        {
            _write.Release();
        }
    }

    internal Task SaveScannersAsync(IReadOnlyList<ScannerOptions> scanners, string? oldName, string? newName, string changedBy, CancellationToken cancellationToken) =>
        SaveAsync(ScannersKey, new ScannerSection(Guid.NewGuid(), [.. scanners]), changedBy, cancellationToken, oldName, newName);

    // The export and restore know the sections as values, not by how they are stored.
    internal static GeneralSettings? ReadGeneral(string json) => JsonSerializer.Deserialize<GeneralSettings>(json, Json);
    internal static IReadOnlyList<ScannerOptions>? ReadScanners(string json) => JsonSerializer.Deserialize<ScannerSection>(json, Json)?.Scanners;
    internal static string Write(GeneralSettings settings) => JsonSerializer.Serialize(settings, Json);
    internal static string Write(IReadOnlyList<ScannerOptions> scanners) => JsonSerializer.Serialize(new ScannerSection(Guid.NewGuid(), [.. scanners]), Json);

    T? Read<T>(string key) where T : class
    {
        var rows = Rows();
        return rows.TryGetValue(key, out var row) ? JsonSerializer.Deserialize<T>(row.Json, Json) : null;
    }

    SettingChange? Change(string key) =>
        Rows().TryGetValue(key, out var row) ? new SettingChange(row.ChangedBy, row.Changed) : null;

    // Read synchronously once: the options pipeline that applies the settings (SettingsOverlay) has no async variant.
    Dictionary<string, SettingRow> Rows()
    {
        lock (_lock)
        {
            if (_rows is not null)
                return _rows;
            using var db = databases.CreateDbContext();
            _rows = db.Settings.AsNoTracking().ToDictionary(r => r.Key);
            LogLoaded(_rows.Count);
            return _rows;
        }
    }

    async Task SaveAsync<T>(string key, T value, string changedBy, CancellationToken cancellationToken, string? oldScannerName = null, string? newScannerName = null)
    {
        var json = JsonSerializer.Serialize(value, Json);
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = Rows();
            await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.Settings.FindAsync([key], cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                row = new SettingRow { Key = key, Json = json, ChangedBy = changedBy, Changed = time.GetUtcNow() };
                db.Settings.Add(row);
            }
            else
            {
                row.Json = json;
                row.ChangedBy = changedBy;
                row.Changed = time.GetUtcNow();
            }
            if (oldScannerName is not null && oldScannerName != newScannerName)
            {
                var accounts = await db.Accounts.Where(a => a.LastScanner != null).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var account in accounts.Where(a => string.Equals(a.LastScanner, oldScannerName, StringComparison.OrdinalIgnoreCase)))
                {
                    account.LastScanner = newScannerName;
                    if (newScannerName is null)
                        account.LastPreset = null;
                }
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            CancellationTokenSource changed;
            lock (_lock)
            {
                _rows = new Dictionary<string, SettingRow>(_rows!) { [key] = row }; // Rows() above filled _rows.
                changed = _changed;
                _changed = new CancellationTokenSource();
            }
            LogSaved(key);
            // Outside the lock: listeners rebuild the options, which reads the rows again.
            await changed.CancelAsync().ConfigureAwait(false);
            changed.Dispose();
        }
        finally
        {
            _write.Release();
        }
    }

    public void Dispose()
    {
        _write.Dispose();
        _changed.Dispose();
    }

    sealed record ScannerSection(Guid Revision, List<ScannerOptions> Scanners);

    [LoggerMessage(Level = LogLevel.Information, Message = "Settings loaded: {Count} sections changed in the UI")]
    partial void LogLoaded(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Settings section {Section} changed")]
    partial void LogSaved(string section);
}
