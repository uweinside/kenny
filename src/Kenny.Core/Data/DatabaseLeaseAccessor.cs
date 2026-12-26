namespace Kenny.Core.Data;

/// <summary>Exposes the host's database lease to maintenance operations.</summary>
public sealed class DatabaseLeaseAccessor
{
    DatabaseLease? _lease;

    public DatabaseLease Current => _lease ?? throw new InvalidOperationException("The database lease is not available.");

    public void Set(DatabaseLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (Interlocked.CompareExchange(ref _lease, lease, null) is not null)
            throw new InvalidOperationException("The database lease is already set.");
    }
}
