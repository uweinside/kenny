using Kenny.Core.Maintenance;

namespace Kenny.Tests.Maintenance;

public sealed class OperationGateTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Maintenance_and_ordinary_work_are_mutually_exclusive()
    {
        var gate = new OperationGate();
        using var first = gate.TryEnter();
        using var second = gate.TryEnter();
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(gate.TryBeginMaintenance());

        first.Dispose();
        first.Dispose();
        Assert.Null(gate.TryBeginMaintenance());
        second.Dispose();
        using var maintenance = gate.TryBeginMaintenance();
        Assert.NotNull(maintenance);
        Assert.Null(gate.TryBeginMaintenance());
        Assert.Null(gate.TryEnter());

        maintenance.Dispose();
        using var after = gate.TryEnter();
        Assert.NotNull(after);
    }

    [Fact]
    public async Task Work_waits_until_maintenance_has_finished()
    {
        var gate = new OperationGate();
        using var maintenance = gate.TryBeginMaintenance();
        Assert.NotNull(maintenance);
        var work = gate.EnterAsync(TestContext.Current.CancellationToken).AsTask();
        Assert.False(work.IsCompleted);

        maintenance.Dispose();

        using var lease = await work;
        Assert.Null(gate.TryBeginMaintenance());
    }

    [Fact]
    public async Task Waiting_work_can_be_cancelled()
    {
        var gate = new OperationGate();
        using var maintenance = gate.TryBeginMaintenance();
        using var cancellation = new CancellationTokenSource();
        var work = gate.EnterAsync(cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
    }

    [Fact]
    public async Task Maintenance_cancels_background_work_and_excludes_new_entries_until_it_finishes()
    {
        var gate = new OperationGate();
        using var first = await gate.EnterBackgroundAsync(Ct);
        using var second = await gate.EnterBackgroundAsync(Ct);
        Assert.Null(gate.TryBeginMaintenance());

        var start = gate.BeginMaintenanceAsync(s_timeout, TimeProvider.System, Ct).AsTask();
        Assert.True(first.CancellationToken.IsCancellationRequested);
        Assert.True(second.CancellationToken.IsCancellationRequested);
        Assert.False(start.IsCompleted);
        Assert.Null(gate.TryEnter());
        Assert.Null(gate.TryBeginMaintenance());
        Assert.Null(await gate.BeginMaintenanceAsync(s_timeout, TimeProvider.System, Ct));
        var foreground = gate.EnterAsync(Ct).AsTask();
        var background = gate.EnterBackgroundAsync(Ct).AsTask();
        Assert.False(foreground.IsCompleted);
        Assert.False(background.IsCompleted);

        first.Dispose();
        first.Dispose();
        Assert.False(start.IsCompleted);
        second.Dispose();
        using var maintenance = await start;
        Assert.NotNull(maintenance);
        Assert.Null(gate.TryEnter());
        Assert.False(foreground.IsCompleted);
        Assert.False(background.IsCompleted);

        maintenance.Dispose();
        using var ordinary = await foreground.WaitAsync(s_timeout, Ct);
        using var next = await background.WaitAsync(s_timeout, Ct);
        Assert.False(next.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Foreground_work_refuses_maintenance_immediately_without_cancelling_background_work()
    {
        var gate = new OperationGate();
        using var foreground = await gate.EnterAsync(Ct);
        using var background = await gate.EnterBackgroundAsync(Ct);

        var attempt = gate.BeginMaintenanceAsync(s_timeout, TimeProvider.System, Ct);
        Assert.True(attempt.IsCompletedSuccessfully);
        Assert.Null(await attempt);
        Assert.False(background.CancellationToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_abandoned_request_reopens_the_gate_before_interrupted_work_leaves(bool cancel)
    {
        var gate = new OperationGate();
        var clock = new ManualTimer();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var held = await gate.EnterBackgroundAsync(Ct);
        using var finishCallback = new ManualResetEventSlim();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = held.CancellationToken.Register(() =>
        {
            callbackStarted.SetResult();
            finishCallback.Wait(Ct);
        });

        var attempt = gate.BeginMaintenanceAsync(s_timeout, clock, cancellation.Token).AsTask();
        try
        {
            await callbackStarted.Task.WaitAsync(s_timeout, Ct);
            var foreground = gate.EnterAsync(Ct).AsTask();
            var background = gate.EnterBackgroundAsync(Ct).AsTask();
            Assert.False(foreground.IsCompleted);
            Assert.False(background.IsCompleted);
            if (cancel)
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(s_timeout, Ct));
            }
            else
            {
                clock.Fire();
                Assert.Null(await attempt.WaitAsync(s_timeout, Ct));
            }

            using var resumed = await foreground.WaitAsync(s_timeout, Ct);
            using var next = await background.WaitAsync(s_timeout, Ct);
            Assert.False(next.CancellationToken.IsCancellationRequested);
            Assert.True(held.CancellationToken.IsCancellationRequested);
        }
        finally
        {
            finishCallback.Set();
        }
    }

    sealed class ManualTimer : TimeProvider
    {
        Action? _fire;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _fire = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Fire() => Assert.IsType<Action>(_fire)();
    }

    [Fact]
    public async Task A_pause_asks_background_work_to_leave_and_lets_ordinary_work_continue()
    {
        var gate = new OperationGate();
        var running = await gate.EnterBackgroundAsync(Ct);
        var pausing = gate.PauseBackgroundAsync(s_timeout, TimeProvider.System, Ct).AsTask();
        await WaitForCancellationAsync(running.CancellationToken);
        Assert.False(pausing.IsCompleted);
        running.Dispose();
        using var pause = await pausing;
        Assert.NotNull(pause);

        var background = gate.EnterBackgroundAsync(Ct).AsTask();
        Assert.False(background.IsCompleted);
        using (var work = gate.TryEnter())
            Assert.NotNull(work);
        Assert.Null(await gate.PauseBackgroundAsync(s_timeout, TimeProvider.System, Ct));
        // Maintenance can begin and end inside a pause; the background still waits for the pause.
        using (var maintenance = await gate.BeginMaintenanceAsync(s_timeout, TimeProvider.System, Ct))
            Assert.NotNull(maintenance);
        await Task.Delay(50, Ct);
        Assert.False(background.IsCompleted);

        pause.Dispose();
        using var lease = await background.WaitAsync(s_timeout, Ct);
        Assert.False(lease.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task A_pause_and_maintenance_that_wait_for_the_same_background_work_both_begin()
    {
        var gate = new OperationGate();
        var running = await gate.EnterBackgroundAsync(Ct);
        var pausing = gate.PauseBackgroundAsync(s_timeout, TimeProvider.System, Ct).AsTask();
        var maintaining = gate.BeginMaintenanceAsync(s_timeout, TimeProvider.System, Ct).AsTask();

        running.Dispose();

        using var pause = await pausing;
        using var maintenance = await maintaining;
        Assert.NotNull(pause);
        Assert.NotNull(maintenance);
    }

    [Fact]
    public async Task A_pause_that_background_work_ignores_is_given_up()
    {
        var gate = new OperationGate();
        using var stubborn = await gate.EnterBackgroundAsync(Ct);

        Assert.Null(await gate.PauseBackgroundAsync(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct));

        using var next = await gate.EnterBackgroundAsync(Ct);
        Assert.False(next.CancellationToken.IsCancellationRequested);
    }

    static async Task WaitForCancellationAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource();
        await using var registration = token.Register(cancelled.SetResult);
        await cancelled.Task.WaitAsync(s_timeout, Ct);
    }
}
