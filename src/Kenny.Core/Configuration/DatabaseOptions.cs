namespace Kenny.Core.Configuration;

/// <summary>
/// The PostgreSQL database (docs/design.md, "Configuration"). Not editable in the UI, like addresses and secrets
/// (decision 22). The password is read from <see cref="PasswordFile"/>, never set here.
/// </summary>
public sealed class DatabaseOptions
{
    /// <summary>The configuration section, read directly by the host: the options are built from the database's settings.</summary>
    public const string Section = KennyOptions.Section + ":Database";

    /// <summary>Host name or address; the service name in the Compose file on the NAS.</summary>
    public string Host { get; set; } = "postgres";

    public int Port { get; set; } = 5432;

    public string Name { get; set; } = "kenny";

    public string User { get; set; } = "kenny";

    /// <summary>File holding only the password, mode 600.</summary>
    public string PasswordFile { get; set; } = "/run/secrets/postgres_password";

    /// <summary>
    /// Whether Kenny applies pending migrations when it starts. When off, it starts only against a database that matches
    /// its migrations exactly, and <c>kenny database migrate</c> applies them (docs/deployment.md, "Database migrations").
    /// </summary>
    public bool MigrateOnStartup { get; set; } = true;
}
