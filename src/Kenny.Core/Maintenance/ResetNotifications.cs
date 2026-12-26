namespace Kenny.Core.Maintenance;

/// <summary>Notifies connected clients when a data reset has completed.</summary>
public sealed class ResetNotifications
{
    /// <summary>Raised with the initiating circuit's identifier, if there is one.</summary>
    public event Action<Guid?>? Completed;

    /// <summary>Notifies clients after data and caches have been cleared.</summary>
    public void NotifyCompleted(Guid? initiatingCircuit) => Completed?.Invoke(initiatingCircuit);
}
