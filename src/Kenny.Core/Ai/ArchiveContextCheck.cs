using Kenny.Core.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Ai;

/// <summary>
/// Loads the archive context from PostgreSQL. On the first start, the configured private <c>context.json</c> is imported
/// once and all D2 vocabulary tables are populated. A later start no longer depends on the file.
/// </summary>
public sealed partial class ArchiveContextCheck(ArchiveContextStore store, ILogger<ArchiveContextCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            // FormatException names keys only. A JsonException may include the invalid token.
            var reason = ex is FormatException ? ex.Message : ex.GetType().Name;
            throw new InvalidOperationException($"Archive context could not be initialised: {reason}", ex);
        }
        LogChecked();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive context ready")]
    partial void LogChecked();
}
