namespace Kenny.Core.Settings;

/// <summary>Serializes scanner changes with the creation of capture jobs.</summary>
public sealed class ScannerSettingsGate : IDisposable
{
    internal SemaphoreSlim Semaphore { get; } = new(1, 1);

    public void Dispose() => Semaphore.Dispose();
}
