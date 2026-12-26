using Npgsql;

namespace Kenny.Core.Data;

/// <summary>
/// Coordinates exclusive maintenance (a development reset or a garbage collection) with other Kenny processes using
/// the same database.
/// </summary>
public sealed class DatabaseLease : IAsyncDisposable
{
    const long LockId = 0x4b454e4e59525354;
    readonly NpgsqlConnection _connection;

    DatabaseLease(NpgsqlConnection connection) => _connection = connection;

    public static async Task<DatabaseLease> AcquireAsync(DatabaseConnection database, CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = false };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock_shared(@id)", connection);
            command.Parameters.AddWithValue("id", LockId);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException("The database is under exclusive maintenance by another Kenny process.");
            return new DatabaseLease(connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> TryResetLockAsync(CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@id)", _connection);
        command.Parameters.AddWithValue("id", LockId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    public async Task ReleaseResetLockAsync(CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@id)", _connection);
        command.Parameters.AddWithValue("id", LockId);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            throw new InvalidOperationException("The exclusive maintenance lock was lost.");
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
