using Kenny.Core.Configuration;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>
/// The archive context from PostgreSQL. Before startup initialisation, tests and standalone services fall back to the
/// configured synthetic file. A database change applies immediately.
/// </summary>
public sealed partial class ArchiveContextProvider(
    ArchiveContextStore store,
    IOptionsMonitor<KennyOptions> options,
    ILogger<ArchiveContextProvider> logger)
{
    readonly Lock _lock = new();
    (string Path, DateTime Written, ArchiveContext Context)? _cached;

    /// <summary>True once the context comes from PostgreSQL, false while the configured file stands in for it.</summary>
    public bool Stored => store.Current is not null;

    public ArchiveContext? Get()
    {
        if (store.Current is { } stored)
            return stored;
        var path = options.CurrentValue.Context.File;
        lock (_lock)
        {
            if (!File.Exists(path))
            {
                LogMissing(path);
                return null;
            }
            var written = File.GetLastWriteTimeUtc(path);
            if (_cached is { } cached && cached.Path == path && cached.Written == written)
                return cached.Context;
            try
            {
                var context = ArchiveContext.Load(path);
                _cached = (path, written, context);
                LogLoaded(path);
                return context;
            }
            catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                // The message names keys, never values: the file is private.
                LogInvalid(path, ex.GetType().Name);
                return null;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Context file {Path} not found; the AI step is skipped")]
    partial void LogMissing(string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Context file {Path} loaded")]
    partial void LogLoaded(string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Context file {Path} is invalid ({Error}); the AI step is skipped")]
    partial void LogInvalid(string path, string error);
}
