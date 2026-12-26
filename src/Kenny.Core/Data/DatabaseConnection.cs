using Kenny.Core.Configuration;
using Npgsql;

namespace Kenny.Core.Data;

/// <summary>
/// The connection to PostgreSQL, built from <see cref="DatabaseOptions"/>. Registered by the host from the configuration,
/// not read from <see cref="KennyOptions"/>, because the options themselves are built from the settings in the database.
/// The password is read from its file once, on first use; it never appears in a setting, a log or an exception message.
/// </summary>
public sealed class DatabaseConnection
{
    readonly Lazy<string> _connectionString;

    public DatabaseConnection(DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        _connectionString = new Lazy<string>(Build);
    }

    public DatabaseOptions Options { get; }

    /// <summary>The connection string with the password. Only for Npgsql: never log or show it.</summary>
    public string ConnectionString => _connectionString.Value;

    /// <summary>Whether the password file exists and is not empty; checked at start before the first connection.</summary>
    public bool HasPassword => ReadPassword() is not null;

    string? ReadPassword()
    {
        var file = HomePath.Expand(Options.PasswordFile);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return null;
        var password = File.ReadAllText(file).TrimEnd('\r', '\n');
        return password.Length == 0 ? null : password;
    }

    string Build()
    {
        var password = ReadPassword()
            ?? throw new InvalidOperationException("The database password file (Kenny:Database:PasswordFile) is missing or empty.");
        return new NpgsqlConnectionStringBuilder
        {
            Host = Options.Host,
            Port = Options.Port,
            Database = Options.Name,
            Username = Options.User,
            Password = password,
            ApplicationName = "kenny",
        }.ConnectionString;
    }
}
