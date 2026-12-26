using Kenny.Core.Data;

namespace Kenny.Web.Access;

/// <summary>
/// <c>kenny database migrate|status</c>: the explicit migration step of a deployment (docs/deployment.md,
/// "Database migrations"). It prints migration names only.
/// </summary>
public sealed class DatabaseCommand(DatabaseStartup startup, DatabaseConnection connection, TextWriter output)
{
    public const string Name = "database";

    const string Usage = """
        Usage:
          kenny database migrate   apply pending migrations
          kenny database status    show applied and pending migrations
        """;

    /// <summary>Runs the command after <c>database</c>; returns the exit code (0 current, 1 not current or failed, 2 usage).</summary>
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args is not (["migrate"] or ["status"]))
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return 2;
        }

        var connected = await startup.ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (connected != DatabaseStartResult.Ready)
            return await FailedAsync(connected).ConfigureAwait(false);
        var schema = await startup.ReadSchemaAsync(cancellationToken).ConfigureAwait(false);
        return args[0] == "status"
            ? await StatusAsync(schema).ConfigureAwait(false)
            : await MigrateAsync(schema, cancellationToken).ConfigureAwait(false);
    }

    async Task<int> StatusAsync(DatabaseSchema schema)
    {
        await output.WriteLineAsync($"Applied: {schema.Applied.Count}, latest {Latest(schema)}.").ConfigureAwait(false);
        foreach (var migration in schema.Pending)
            await output.WriteLineAsync($"Pending: {migration}").ConfigureAwait(false);
        foreach (var migration in schema.Unknown)
            await output.WriteLineAsync($"Unknown (the database is newer than this Kenny): {migration}").ConfigureAwait(false);
        if (schema.IsCurrent)
            await output.WriteLineAsync("The database is up to date.").ConfigureAwait(false);
        return schema.IsCurrent ? 0 : 1;
    }

    async Task<int> MigrateAsync(DatabaseSchema schema, CancellationToken cancellationToken)
    {
        DatabaseLease? lease = null;
        try
        {
            var result = await startup.MigrateAsync(async token =>
                lease = await DatabaseLease.AcquireAsync(connection, token).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            if (result != DatabaseStartResult.Ready)
                return await FailedAsync(result).ConfigureAwait(false);
            var current = await startup.ReadSchemaAsync(cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync($"Applied {schema.Pending.Count} migrations; the database is at {Latest(current)}.").ConfigureAwait(false);
            return 0;
        }
        finally
        {
            if (lease is not null)
                await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    static string Latest(DatabaseSchema schema) => schema.Applied.Count > 0 ? schema.Applied[^1] : "none";

    async Task<int> FailedAsync(DatabaseStartResult result)
    {
        await output.WriteLineAsync($"Failed: {result}. The log says why.").ConfigureAwait(false);
        return 1;
    }
}
