using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Maintenance;
using Kenny.Core.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Paperless;

/// <summary>Runs a verified import of the development Paperless archive independently of the browser circuit.</summary>
public sealed partial class DevPaperlessImport(
    IHostApplicationLifetime lifetime,
    IOptions<KennyOptions> configured,
    IOptionsMonitor<KennyOptions> current,
    IOptions<DevPaperlessImportOptions> settings,
    AccountService accounts,
    PaperlessClient paperless,
    PaperlessImporter importer,
    OperationGate operationGate,
    ArchiveContextStore archiveContext,
    ILogger<DevPaperlessImport> logger) : IHostedService
{
    const string SourceNamespace = "paperless:development";
    readonly Lock _lock = new();
    DevPaperlessImportState _state;
    PaperlessProblem? _coverageProblem;
    DevPaperlessImportFailure? _failure;
    IReadOnlyList<PaperlessImportReport.Issue> _issues = [];
    Guid? _jobId;
    Task _work = Task.CompletedTask;

    /// <summary>Starts or resumes the exact import for a current administrator.</summary>
    public Task<DevPaperlessImportState> StartAsync(SignedInUser? caller, CancellationToken cancellationToken) =>
        StartAsync(caller, PaperlessImportMode.Exact, cancellationToken);

    /// <summary>Starts or resumes the import for a current administrator with one explicit policy.</summary>
    public async Task<DevPaperlessImportState> StartAsync(
        SignedInUser? caller, PaperlessImportMode mode, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown Paperless import mode.");
        var operation = await operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        var transferred = false;
        try
        {
            if (caller is null || !await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
                return DevPaperlessImportState.Unauthorized;
            if (!IsDevelopmentTarget(configured.Value.Paperless)
                || !IsDevelopmentTarget(current.CurrentValue.Paperless))
                return DevPaperlessImportState.InvalidTarget;

            lock (_lock)
            {
                if (lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    _state = DevPaperlessImportState.Failed;
                    _failure = DevPaperlessImportFailure.Interrupted;
                    return _state;
                }
                if (_state == DevPaperlessImportState.Running)
                    return _state;
                _state = DevPaperlessImportState.Running;
                _coverageProblem = null;
                _failure = null;
                _issues = [];
                _jobId = null;
                _work = Task.Run(async () =>
                {
                    using (operation)
                        await RunAsync(caller.Id, mode, lifetime.ApplicationStopping).ConfigureAwait(false);
                }, CancellationToken.None);
                transferred = true;
                return _state;
            }
        }
        finally
        {
            if (!transferred)
                operation.Dispose();
        }
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Forgets the previous import status after an exclusive reset.</summary>
    public void ForgetStatus()
    {
        lock (_lock)
        {
            _state = DevPaperlessImportState.Idle;
            _coverageProblem = null;
            _failure = null;
            _issues = [];
            _jobId = null;
        }
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task work;
        lock (_lock)
            work = _work;
        // The database lease must outlive the import even if the host's shutdown deadline expires.
        await work.ConfigureAwait(false);
    }

    /// <summary>Reads a progress snapshot without returning private source values.</summary>
    public async Task<DevPaperlessImportStatus> GetAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null || !await IsAdminAsync(caller, cancellationToken).ConfigureAwait(false))
            return new(DevPaperlessImportState.Unauthorized);
        DevPaperlessImportState state;
        PaperlessProblem? problem;
        Guid? id;
        DevPaperlessImportFailure? failure;
        IReadOnlyList<PaperlessImportReport.Issue> issues;
        lock (_lock)
        {
            state = _state;
            problem = _coverageProblem;
            id = _jobId;
            failure = _failure;
            issues = _issues;
        }
        var result = id is { } jobId
            ? await importer.GetAsync(jobId, cancellationToken).ConfigureAwait(false)
            : await importer.GetAsync(caller.Id, SourceNamespace, cancellationToken).ConfigureAwait(false);
        if (result is not null && id is null)
        {
            lock (_lock)
            {
                // A run that is still checking its source, or that failed there, has no job. The row is an earlier run's: it
                // must neither end this run, which would allow a second one beside it, nor hide its failure.
                if (_state == DevPaperlessImportState.Idle)
                {
                    _jobId = result.JobId;
                    _state = result.State switch
                    {
                        PaperlessImportJobState.Completed when result.IsReconciled => DevPaperlessImportState.Completed,
                        PaperlessImportJobState.Failed => DevPaperlessImportState.Failed,
                        _ => DevPaperlessImportState.Paused,
                    };
                }
                state = _state;
                id = _jobId;
            }
        }
        return new(state, problem, result) { Failure = failure, Issues = issues };
    }

    async Task RunAsync(int ownerId, PaperlessImportMode mode, CancellationToken cancellationToken)
    {
        var readingExport = true;
        try
        {
            await archiveContext.InitializeAfterResetAsync(cancellationToken).ConfigureAwait(false);
            var folder = HomePath.Expand(settings.Value.PaperlessExportFolder);
            if (!Path.IsPathFullyQualified(folder))
                throw new InvalidDataException("The export folder must be an absolute path.");
            var source = await PaperlessExportSource.ReadAsync(folder, cancellationToken).ConfigureAwait(false);
            readingExport = false;
            var coverage = await paperless.CheckCoverageAsync(source.Export(), cancellationToken).ConfigureAwait(false);
            if (!coverage.Succeeded)
            {
                lock (_lock)
                {
                    _coverageProblem = coverage.Problem;
                    _state = DevPaperlessImportState.Failed;
                }
                return;
            }
            var report = PaperlessImportDryRun.Map(source.Export(), SourceNamespace).Report;
            lock (_lock)
                _issues = report.Issues;
            var prepared = await importer.StartAsync(ownerId, SourceNamespace, source, mode, cancellationToken).ConfigureAwait(false);
            lock (_lock)
                _jobId = prepared.JobId;
            var result = prepared.State == PaperlessImportJobState.Failed
                ? await importer.RetryAsync(prepared.JobId, source, cancellationToken).ConfigureAwait(false)
                : await importer.ResumeAsync(prepared.JobId, source, cancellationToken).ConfigureAwait(false);
            lock (_lock)
                _state = result.State switch
                {
                    PaperlessImportJobState.Completed when result.IsReconciled => DevPaperlessImportState.Completed,
                    PaperlessImportJobState.Paused => DevPaperlessImportState.Paused,
                    _ => DevPaperlessImportState.Failed,
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_lock)
            {
                _state = DevPaperlessImportState.Failed;
                _failure = DevPaperlessImportFailure.Interrupted;
            }
            LogStopped(logger);
        }
        catch (Exception exception)
        {
            lock (_lock)
            {
                _state = DevPaperlessImportState.Failed;
                _failure = readingExport ? exception switch
                {
                    FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => DevPaperlessImportFailure.ExportUnavailable,
                    InvalidDataException or JsonException or InvalidOperationException or ArgumentException => DevPaperlessImportFailure.InvalidExport,
                    IOException => DevPaperlessImportFailure.ExportUnavailable,
                    _ => DevPaperlessImportFailure.ImportFailed,
                } : DevPaperlessImportFailure.ImportFailed;
            }
            LogFailed(logger, exception.GetType().Name);
        }
    }

    async Task<bool> IsAdminAsync(SignedInUser? caller, CancellationToken cancellationToken) =>
        caller is not null
        && await accounts.CurrentAsync(caller.Id, caller.SecurityStamp, cancellationToken).ConfigureAwait(false) is { IsAdmin: true };

    internal static bool IsDevelopmentTarget(PaperlessOptions options) =>
        Uri.TryCreate(options.Url, UriKind.Absolute, out var address)
        && address.Scheme == Uri.UriSchemeHttps
        && string.Equals(address.Host, "dev.paperless.home.arpa", StringComparison.OrdinalIgnoreCase)
        && address.IsDefaultPort && address.AbsolutePath == "/"
        && string.IsNullOrEmpty(address.UserInfo) && string.IsNullOrEmpty(address.Query)
        && string.IsNullOrEmpty(address.Fragment) && string.IsNullOrWhiteSpace(options.HostHeader);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Development Paperless import stopped during shutdown")]
    static partial void LogStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Development Paperless import failed ({ExceptionType})")]
    static partial void LogFailed(ILogger logger, string exceptionType);
}
