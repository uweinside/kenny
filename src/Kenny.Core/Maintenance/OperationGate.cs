using Microsoft.Extensions.Logging;

namespace Kenny.Core.Maintenance;

/// <summary>Excludes a destructive maintenance operation from other application work.</summary>
public sealed partial class OperationGate(ILogger<OperationGate>? logger = null)
{
    readonly Lock _sync = new();
    int _active;
    int _background;
    BackgroundWork? _backgroundWork;
    TaskCompletionSource? _drained; // Shared by everyone who waits for the background, until the last of it has left.
    TaskCompletionSource? _released;
    TaskCompletionSource? _resumed;

    /// <summary>Whether an operation keeps the background out, and may be locking the tables it reads.</summary>
    public bool IsBackgroundPaused
    {
        get
        {
            lock (_sync)
                return _resumed is not null;
        }
    }

    /// <summary>Enters ordinary work, or returns null while maintenance is pending or running.</summary>
    public IDisposable? TryEnter()
    {
        lock (_sync)
        {
            if (_released is not null)
                return null;
            _active++;
            return new Lease(this, maintenance: false);
        }
    }

    /// <summary>Enters ordinary work, waiting until pending or active maintenance releases the gate.</summary>
    public async ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_sync)
            {
                if (_released is null)
                {
                    _active++;
                    return new Lease(this, maintenance: false);
                }
                wait = _released.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Enters interruptible background work, waiting for any pending or active maintenance.</summary>
    public async ValueTask<BackgroundLease> EnterBackgroundAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task wait;
            lock (_sync)
            {
                if (_released is null && _resumed is null)
                {
                    var work = _backgroundWork ??= new();
                    work.Active++;
                    _background++;
                    return new BackgroundLease(() => LeaveBackground(work), work.Stop.Token);
                }
                wait = (_released ?? _resumed)!.Task; // One of the two is set, or the work would have entered.
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Enters maintenance only when no other work is active.</summary>
    public IDisposable? TryBeginMaintenance()
    {
        lock (_sync)
        {
            if (_released is not null || _active != 0 || _background != 0)
                return null;
            _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Lease(this, maintenance: true);
        }
    }

    /// <summary>Refuses active foreground work, but asks background work to leave before entering maintenance.</summary>
    public async ValueTask<IDisposable?> BeginMaintenanceAsync(
        TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        Task drained;
        BackgroundWork? work;
        lock (_sync)
        {
            if (_released is not null || _active != 0)
                return null;
            _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_background == 0)
                return new Lease(this, maintenance: true);
            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = _drained.Task;
            work = _backgroundWork;
            _backgroundWork = null;
            if (work is not null)
                work.Cancelling = true;
        }

        var acquired = false;
        try
        {
            if (work is not null)
                _ = CancelBackgroundAsync(work);
            await drained.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            acquired = true;
            return new Lease(this, maintenance: true);
        }
        catch (TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            if (!acquired)
                Leave(maintenance: true);
        }
    }

    /// <summary>
    /// Keeps background work out while ordinary work goes on, for an operation that locks tables the background reads.
    /// Running background work is asked to leave first; null when it does not within <paramref name="timeout"/>, or
    /// while maintenance or another pause is active.
    /// </summary>
    public async ValueTask<IDisposable?> PauseBackgroundAsync(TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        Task drained = Task.CompletedTask;
        BackgroundWork? work = null;
        lock (_sync)
        {
            if (_released is not null || _resumed is not null)
                return null;
            _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_background > 0)
            {
                _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = _drained.Task;
                work = _backgroundWork;
                _backgroundWork = null;
                if (work is not null)
                    work.Cancelling = true;
            }
        }

        var paused = false;
        try
        {
            if (work is not null)
                _ = CancelBackgroundAsync(work);
            await drained.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
            paused = true;
            return new Pause(this);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            if (!paused)
                Resume();
        }
    }

    void Resume()
    {
        TaskCompletionSource? resumed;
        lock (_sync)
        {
            resumed = _resumed;
            _resumed = null;
        }
        resumed?.TrySetResult();
    }

    async Task CancelBackgroundAsync(BackgroundWork work)
    {
        try
        {
            await work.Stop.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException exception)
        {
            if (logger is not null)
                LogCancellationFailed(logger, exception.InnerExceptions.Count);
        }
        finally
        {
            bool dispose;
            lock (_sync)
            {
                work.Cancelling = false;
                dispose = work.Active == 0;
            }
            if (dispose)
                work.Stop.Dispose();
        }
    }

    void LeaveBackground(BackgroundWork work)
    {
        bool dispose;
        lock (_sync)
        {
            if (--work.Active == 0 && _backgroundWork == work)
                _backgroundWork = null;
            dispose = work.Active == 0 && !work.Cancelling;
            if (--_background == 0)
            {
                _drained?.TrySetResult();
                _drained = null;
            }
        }
        if (dispose)
            work.Stop.Dispose();
    }

    void Leave(bool maintenance)
    {
        TaskCompletionSource? released = null;
        lock (_sync)
        {
            if (maintenance)
            {
                released = _released;
                _released = null;
            }
            else
                _active--;
        }
        released?.TrySetResult();
    }

    /// <summary>An active background operation whose token is cancelled when maintenance requests the gate.</summary>
    public sealed class BackgroundLease : IDisposable
    {
        Action? _release;

        internal BackgroundLease(Action release, CancellationToken cancellationToken)
        {
            _release = release;
            CancellationToken = cancellationToken;
        }

        public CancellationToken CancellationToken { get; }

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    // After a timeout, cancelled leases may coexist with a new, uncancelled group.
    sealed class BackgroundWork
    {
        public CancellationTokenSource Stop { get; } = new();
        public int Active { get; set; }
        public bool Cancelling { get; set; }
    }

    sealed class Pause(OperationGate owner) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Resume();
        }
    }

    sealed class Lease(OperationGate owner, bool maintenance) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Leave(maintenance);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Callbacks} background cancellation callbacks failed during maintenance")]
    static partial void LogCancellationFailed(ILogger logger, int callbacks);
}
