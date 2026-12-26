namespace Kenny.Core.Jobs;

/// <summary>Tells open pages that a job changed, so they can reload it.</summary>
public sealed class JobEvents
{
    public event EventHandler<string>? Changed;

    internal void Raise(string jobId) => Changed?.Invoke(this, jobId);
}
