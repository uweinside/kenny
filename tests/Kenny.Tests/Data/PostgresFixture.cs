using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Kenny.Tests.Data.PostgresFixture))]

namespace Kenny.Tests.Data;

/// <summary>
/// One PostgreSQL container per test run, started by the first test that needs a database, with the image pinned in <c>deploy/dev/compose.yml</c>. The migrations are
/// applied once to a template database; each test gets its own copy (<see cref="CreateDatabase"/>), which is fast.
/// Without Docker the database tests skip with a clear message.
/// </summary>
public sealed partial class PostgresFixture : IAsyncLifetime
{
    const string Template = "kenny_template";
    const string User = "kenny";
    // A throwaway password for a container that lives as long as the test run and listens on a random local port.
    const string Password = "kenny-tests";

    static PostgresFixture? _instance;

    readonly SemaphoreSlim _create = new(1, 1);
    readonly TempFolder _secrets = new();
    PostgreSqlContainer? _container;
    string? _unavailable;
    int _next;

    /// <summary>The fixture of this test run; xUnit creates it before the first test.</summary>
    public static PostgresFixture Instance => _instance ?? throw new InvalidOperationException("The PostgreSQL fixture has not started.");

    /// <summary>The image of the development database, so tests and development run the same PostgreSQL.</summary>
    public static string Image => ImageIn(Path.Combine(AppContext.BaseDirectory, "deploy", "dev", "compose.yml"), "pgvector/pgvector");

    /// <summary>The first <c>image:</c> in a Compose file that starts with <paramref name="repository"/>.</summary>
    public static string ImageIn(string composeFile, string repository) =>
        ImageLine().Matches(File.ReadAllText(composeFile)).Select(m => m.Groups[1].Value).FirstOrDefault(i => i.StartsWith(repository + ":", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No {repository} image in {composeFile}.");

    string PasswordFile => Path.Combine(_secrets.Path, "postgres_password");

    public async ValueTask InitializeAsync()
    {
        _instance = this;
        await File.WriteAllTextAsync(PasswordFile, Password);
    }

    // Started by the first test that needs a database, so a run of tests that need none never starts a container.
    void EnsureStarted()
    {
        if (_container is not null || _unavailable is not null)
            return;
        PostgreSqlContainer container;
        try
        {
            container = new PostgreSqlBuilder(Image)
                .WithDatabase(Template)
                .WithUsername(User)
                .WithPassword(Password)
                .Build();
        }
        catch (DockerUnavailableException e)
        {
            _unavailable = "Docker is not available, so the database tests are skipped (AGENTS.md, Tests): " + e.Message;
            return;
        }
        container.StartAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        _container = container;

        // Without pooling, no connection to the template stays open; CREATE DATABASE … TEMPLATE refuses a template in use.
        var template = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Pooling = false }.ConnectionString;
        var builder = new DbContextOptionsBuilder<KennyDb>();
        KennyDb.Configure(builder, template);
        using var db = new KennyDb(builder.Options);
        db.Database.Migrate();
    }

    /// <summary>
    /// A new database for one test: a copy of the migrated template, or an empty one with <paramref name="empty"/>.
    /// Skips the test when Docker is not available.
    /// </summary>
    public TestDatabase CreateDatabase(bool empty = false)
    {
        _create.Wait(TestContext.Current.CancellationToken);
        PostgreSqlContainer? container;
        var name = $"test_{Interlocked.Increment(ref _next)}";
        try
        {
            EnsureStarted();
            Assert.SkipWhen(_unavailable is not null, _unavailable ?? "");
            container = _container ?? throw new InvalidOperationException("The PostgreSQL container did not start.");
            // Names are generated here, not input.
            Execute(empty ? $"CREATE DATABASE {name}" : $"CREATE DATABASE {name} TEMPLATE {Template}");
        }
        finally
        {
            _create.Release();
        }
        return new TestDatabase(this, new Kenny.Core.Configuration.DatabaseOptions
        {
            Host = container.Hostname,
            Port = container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort),
            Name = name,
            User = User,
            PasswordFile = PasswordFile,
        });
    }

    internal void Drop(string name) => Execute($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");

    void Execute(string sql)
    {
        var container = _container ?? throw new InvalidOperationException("The PostgreSQL container did not start.");
        var maintenance = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = "postgres", Pooling = false }.ConnectionString;
        using var connection = new NpgsqlConnection(maintenance);
        connection.Open();
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
            await _container.DisposeAsync();
        _create.Dispose();
        _secrets.Dispose();
    }

    [GeneratedRegex(@"^\s*image:\s*(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex ImageLine();
}
