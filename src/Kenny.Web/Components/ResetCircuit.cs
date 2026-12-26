using Kenny.Core.Maintenance;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Kenny.Web.Components;

/// <summary>Reloads a circuit whose displayed data predates a completed reset.</summary>
public sealed partial class ResetCircuit(
    ResetNotifications notifications,
    NavigationManager navigation,
    ILogger<ResetCircuit> logger) : IDisposable
{
    readonly Lock _sync = new();
    Func<Action, Task>? _dispatch;
    bool _disposed;
    bool _stale;

    /// <summary>Identifies the circuit that initiated a reset.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Whether this circuit must not perform further work with its old state.</summary>
    public bool IsStale
    {
        get { lock (_sync) return _stale; }
    }

    /// <summary>Subscribes once, using a component's renderer dispatcher.</summary>
    public void Observe(Func<Action, Task> dispatch)
    {
        lock (_sync)
        {
            if (_disposed || _dispatch is not null)
                return;
            _dispatch = dispatch;
            notifications.Completed += OnCompleted;
        }
    }

    void OnCompleted(Guid? initiatingCircuit)
    {
        Func<Action, Task>? dispatch;
        lock (_sync)
        {
            if (_disposed || initiatingCircuit == Id)
                return;
            _stale = true;
            dispatch = _dispatch;
        }
        if (dispatch is not null)
            _ = ReloadAsync(dispatch);
    }

    async Task ReloadAsync(Func<Action, Task> dispatch)
    {
        try
        {
            await dispatch(() => navigation.Refresh(forceReload: true));
        }
        catch (Exception exception) when (exception is InvalidOperationException or JSDisconnectedException or NavigationException)
        {
            LogReloadFailed(logger, exception.GetType().Name);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            notifications.Completed -= OnCompleted;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not reload a circuit after data reset ({ErrorType})")]
    static partial void LogReloadFailed(ILogger logger, string errorType);
}
