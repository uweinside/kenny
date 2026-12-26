using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kenny.Tests.Data;

/// <summary>One test's own database in the shared PostgreSQL container; dropped on dispose.</summary>
public sealed class TestDatabase : IDisposable, IDbContextFactory<KennyDb>
{
    readonly PostgresFixture _fixture;

    internal TestDatabase(PostgresFixture fixture, DatabaseOptions options)
    {
        _fixture = fixture;
        Options = options;
        Connection = new DatabaseConnection(options);
    }

    /// <summary>Settings as Kenny reads them from <c>Kenny:Database</c>, with a password file.</summary>
    public DatabaseOptions Options { get; }

    public DatabaseConnection Connection { get; }

    /// <summary>The settings for a <see cref="Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory{TEntryPoint}"/>.</summary>
    public IEnumerable<(string Key, string Value)> Settings =>
    [
        ($"{DatabaseOptions.Section}:Host", Options.Host),
        ($"{DatabaseOptions.Section}:Port", Options.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ($"{DatabaseOptions.Section}:Name", Options.Name),
        ($"{DatabaseOptions.Section}:User", Options.User),
        ($"{DatabaseOptions.Section}:PasswordFile", Options.PasswordFile),
    ];

    public KennyDb CreateDbContext()
    {
        var builder = new DbContextOptionsBuilder<KennyDb>();
        KennyDb.Configure(builder, Connection.ConnectionString);
        return new KennyDb(builder.Options);
    }

    public void Dispose()
    {
        using (var connection = new NpgsqlConnection(Connection.ConnectionString))
            NpgsqlConnection.ClearPool(connection);
        _fixture.Drop(Options.Name);
    }
}
