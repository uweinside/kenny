using Kenny.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Core.Data;

/// <summary>
/// Gets the database ready before anything reads it: checks the settings, waits briefly for PostgreSQL and then applies
/// the migrations, or, with <c>Kenny:Database:MigrateOnStartup</c> off, only checks them. The host runs it after building
/// and before starting, because building the options reads the settings from the database. EF Core locks the database
/// while it migrates, so two processes cannot apply the same migration.
/// </summary>
public sealed partial class DatabaseStartup(
    DatabaseConnection connection,
    IDbContextFactory<KennyDb> databases,
    DatabaseTimings timings,
    TimeProvider time,
    ILogger<DatabaseStartup> logger)
{
    // The server is still starting or recovering; worth waiting for.
    const string CannotConnectNow = "57P03";

    public Task<DatabaseStartResult> RunAsync(CancellationToken cancellationToken) => RunAsync(null, cancellationToken);

    /// <summary>Prepares the database, acquiring the host's lease after connection and before migrations.</summary>
    public async Task<DatabaseStartResult> RunAsync(Func<CancellationToken, Task>? beforeMigrations, CancellationToken cancellationToken)
    {
        var connected = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (connected != DatabaseStartResult.Ready)
            return connected;

        if (beforeMigrations is not null)
            await beforeMigrations(cancellationToken).ConfigureAwait(false);

        return connection.Options.MigrateOnStartup
            ? await ApplyAsync(cancellationToken).ConfigureAwait(false)
            : await VerifyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the pending migrations whatever <c>MigrateOnStartup</c> says, for <c>kenny database migrate</c>. Refuses a
    /// newer database, so a deployment of an older image fails here instead of running against it.
    /// </summary>
    public async Task<DatabaseStartResult> MigrateAsync(Func<CancellationToken, Task>? beforeMigrations, CancellationToken cancellationToken)
    {
        var connected = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (connected != DatabaseStartResult.Ready)
            return connected;

        if (beforeMigrations is not null)
            await beforeMigrations(cancellationToken).ConfigureAwait(false);

        var schema = await ReadSchemaAsync(cancellationToken).ConfigureAwait(false);
        if (schema.Unknown.Count > 0)
        {
            LogSchemaNewer(schema.Unknown.Count, schema.Unknown[^1]);
            return DatabaseStartResult.SchemaNewer;
        }
        return await ApplyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks the settings and waits for the server; changes nothing.</summary>
    public async Task<DatabaseStartResult> ConnectAsync(CancellationToken cancellationToken)
    {
        var options = connection.Options;
        var errors = KennyOptionsValidator.CheckDatabase(options);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                LogInvalidSetting(error);
            return DatabaseStartResult.InvalidSettings;
        }
        if (!connection.HasPassword)
        {
            LogNoPassword(options.PasswordFile);
            return DatabaseStartResult.NoPassword;
        }

        return await WaitForConnectionAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Compares the applied migrations with Kenny's own; needs a connection, changes nothing.</summary>
    public async Task<DatabaseSchema> ReadSchemaAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // Asked through the catalog: EF's own reads of a missing history table log an error on an empty database.
        var hasHistory = await db.Database
            .SqlQueryRaw<bool>("""SELECT to_regclass('"__EFMigrationsHistory"') IS NOT NULL AS "Value" """)
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        var applied = hasHistory
            ? (await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList()
            : [];
        var known = db.Database.GetMigrations().ToList();
        return new DatabaseSchema(applied, known.Except(applied).ToList(), applied.Except(known).ToList());
    }

    async Task<DatabaseStartResult> VerifyAsync(CancellationToken cancellationToken)
    {
        var schema = await ReadSchemaAsync(cancellationToken).ConfigureAwait(false);
        if (schema.Unknown.Count > 0)
        {
            LogSchemaNewer(schema.Unknown.Count, schema.Unknown[^1]);
            return DatabaseStartResult.SchemaNewer;
        }
        if (schema.Pending.Count > 0)
        {
            LogMigrationsPending(schema.Pending.Count);
            return DatabaseStartResult.MigrationsPending;
        }
        var latest = schema.Applied.Count > 0 ? schema.Applied[^1] : "none";
        var options = connection.Options;
        LogReady(options.Host, options.Port, options.Name, latest);
        return DatabaseStartResult.Ready;
    }

    async Task<DatabaseStartResult> ApplyAsync(CancellationToken cancellationToken)
    {
        var options = connection.Options;
        try
        {
            await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            // EF reads the history table before creating it and logs the failed read as an error, which would alarm
            // whoever reads the log of a first start. Created here first, the read finds it.
            await db.GetService<IHistoryRepository>().CreateIfNotExistsAsync(cancellationToken).ConfigureAwait(false);
            await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            var latest = db.Database.GetMigrations().LastOrDefault() ?? "none";
            LogReady(options.Host, options.Port, options.Name, latest);
            return DatabaseStartResult.Ready;
        }
        catch (Exception e) when (e is NpgsqlException || e.InnerException is NpgsqlException)
        {
            // EF wraps errors it considers transient in an InvalidOperationException.
            if (logger.IsEnabled(LogLevel.Critical))
            {
                var errorType = e.GetType().Name;
                LogMigrationFailed(errorType);
            }
            return DatabaseStartResult.MigrationFailed;
        }
    }

    async Task<DatabaseStartResult> WaitForConnectionAsync(DatabaseOptions options, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + timings.StartupWait;
        while (true)
        {
            try
            {
                // Npgsql directly: EF's execution strategy would wrap the errors this loop tells apart.
                await using var probe = new NpgsqlConnection(connection.ConnectionString);
                await probe.OpenAsync(cancellationToken).ConfigureAwait(false);
                return DatabaseStartResult.Ready;
            }
            catch (PostgresException e) when (e.SqlState != CannotConnectNow)
            {
                // The server answered: waiting will not help. Do not log its potentially sensitive message.
                LogRefused(options.Host, options.Port, options.Name, e.SqlState);
                return DatabaseStartResult.Refused;
            }
            catch (NpgsqlException e)
            {
                if (time.GetUtcNow() >= deadline)
                {
                    if (logger.IsEnabled(LogLevel.Critical))
                    {
                        var errorType = e.GetType().Name;
                        LogUnreachable(options.Host, options.Port, timings.StartupWait.TotalSeconds, errorType);
                    }
                    return DatabaseStartResult.Unreachable;
                }
                LogWaiting(options.Host, options.Port);
                await Task.Delay(timings.RetryDelay, time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Invalid database setting: {Error}")]
    partial void LogInvalidSetting(string error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database password file {File} (Kenny:Database:PasswordFile) is missing or empty")]
    partial void LogNoPassword(string file);

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for the database at {Host}:{Port}")]
    partial void LogWaiting(string host, int port);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database at {Host}:{Port} did not answer within {Seconds} s: {Reason}")]
    partial void LogUnreachable(string host, int port, double seconds, string reason);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database at {Host}:{Port} refused database {Name}: {SqlState}")]
    partial void LogRefused(string host, int port, string name, string sqlState);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Applying the database migrations failed ({ErrorType})")]
    partial void LogMigrationFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Critical, Message = "{Count} database migrations are pending and Kenny:Database:MigrateOnStartup is off; run `kenny database migrate`")]
    partial void LogMigrationsPending(int count);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database is newer than this Kenny: {Count} unknown migrations up to {Latest}. Use a newer image or restore a matching backup")]
    partial void LogSchemaNewer(int count, string latest);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database {Host}:{Port}/{Name} ready at migration {Migration}")]
    partial void LogReady(string host, int port, string name, string migration);
}
