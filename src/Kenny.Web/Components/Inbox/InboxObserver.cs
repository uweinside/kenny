using Kenny.Core.Jobs;
using Microsoft.AspNetCore.Components;

namespace Kenny.Web.Components.Inbox;

/// <summary>Refreshes an inbox view when persisted jobs change.</summary>
public abstract class InboxObserver : OperationComponentBase, IDisposable
{
    // Blazor supplies injected properties before component initialization.
    [Inject] JobInbox Inbox { get; set; } = null!;
    [Inject] JobEvents Events { get; set; } = null!;

    protected JobInboxSnapshot? Snapshot { get; private set; }
    bool _disposed;
    int _version;

    protected override async Task OnInitializedAsync()
    {
        Events.Changed += OnChanged;
        await RefreshAsync();
    }

    void OnChanged(object? sender, string jobId) => _ = InvokeAsync(RefreshAsync);

    async Task RefreshAsync()
    {
        using var operation = await Gate.EnterAsync(CancellationToken.None);
        if (_disposed || ResetCircuit.IsStale)
            return;
        var version = ++_version;
        var snapshot = await Inbox.GetAsync(CancellationToken.None);
        if (_disposed || version != _version)
            return;
        Snapshot = snapshot;
        StateHasChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        Events.Changed -= OnChanged;
        GC.SuppressFinalize(this);
    }
}
