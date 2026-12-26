using Kenny.Core.Maintenance;
using Microsoft.AspNetCore.Components;

namespace Kenny.Web.Components;

/// <summary>Coordinates component work with an exclusive data reset.</summary>
public abstract class OperationComponentBase : ComponentBase, IHandleEvent
{
    [Inject]
    protected OperationGate Gate { get; set; } = null!; // Blazor supplies injected properties before component initialization.

    [Inject]
    protected ResetCircuit ResetCircuit { get; set; } = null!; // Blazor supplies injected properties before component initialization.

    public override async Task SetParametersAsync(ParameterView parameters)
    {
        ResetCircuit.Observe(action => InvokeAsync(action));
        using var operation = await Gate.EnterAsync(CancellationToken.None);
        if (ResetCircuit.IsStale)
            return;
        await base.SetParametersAsync(parameters);
    }

    async Task IHandleEvent.HandleEventAsync(EventCallbackWorkItem callback, object? argument)
    {
        using var operation = await Gate.EnterAsync(CancellationToken.None);
        if (ResetCircuit.IsStale)
            return;
        var task = callback.InvokeAsync(argument);
        StateHasChanged();
        if (task.IsCompletedSuccessfully || task.IsCanceled)
            return;
        try
        {
            await task;
        }
        catch (OperationCanceledException) when (task.IsCanceled)
        {
            return;
        }
        StateHasChanged();
    }
}
