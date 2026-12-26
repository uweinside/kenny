using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kenny.Tests.Configuration;

public sealed class LoggingConfigurationTests
{
    [Theory]
    [InlineData("Trace", LogLevel.Trace)]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("Information", LogLevel.Information)]
    [InlineData("WARNING", LogLevel.Warning)]
    [InlineData("Error", LogLevel.Error)]
    [InlineData("Critical", LogLevel.Critical)]
    [InlineData("None", LogLevel.None)]
    public void Resolve_accepts_supported_logging_levels(string value, LogLevel expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kenny:Logging:Level"] = value,
            })
            .Build();

        Assert.Equal(expected, LoggingConfiguration.Resolve(configuration));
    }

    [Fact]
    public void Resolve_rejects_unknown_logging_level()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kenny:Logging:Level"] = "Verbose",
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => LoggingConfiguration.Resolve(configuration));

        Assert.Contains("Kenny__Logging__Level", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_uses_information_when_level_is_missing()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.Equal(LogLevel.Information, LoggingConfiguration.Resolve(configuration));
    }

    [Fact]
    public void Resolve_reads_logging_level_from_environment_variable()
    {
        var previous = Environment.GetEnvironmentVariable(LoggingConfiguration.VariableName);
        Environment.SetEnvironmentVariable(LoggingConfiguration.VariableName, "Warning");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddEnvironmentVariables()
                .Build();

            Assert.Equal(LogLevel.Warning, LoggingConfiguration.Resolve(configuration));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LoggingConfiguration.VariableName, previous);
        }
    }

    [Theory]
    [InlineData("Trace", LogLevel.Trace)]
    [InlineData("Debug", LogLevel.Debug)]
    [InlineData("Information", LogLevel.Information)]
    [InlineData("Warning", LogLevel.Warning)]
    [InlineData("Error", LogLevel.Error)]
    [InlineData("Critical", LogLevel.Critical)]
    [InlineData("None", LogLevel.None)]
    public void Production_minimum_applies_even_to_more_specific_category_and_provider_rules(string minimum, LogLevel expected)
    {
        var configuration = Settings(false, new Dictionary<string, string?>
        {
            ["Kenny:Logging:Level"] = minimum,
            ["Logging:LogLevel:Kenny.Core"] = "Trace",
        });
        var sink = new RecordingProvider();
        using var services = new ServiceCollection().AddLogging(logging =>
        {
            logging.AddConfiguration(configuration.GetSection("Logging"));
            logging.AddProvider(sink);
            logging.AddFilter<RecordingProvider>("Kenny.Core.Provider", LogLevel.Trace);
            LoggingConfiguration.Apply(logging, configuration);
        }).BuildServiceProvider();
        var factory = services.GetRequiredService<ILoggerFactory>();
        foreach (var category in new[] { "Kenny.Core.Test", "Kenny.Core.Provider" })
        {
            var logger = factory.CreateLogger(category);
            foreach (var level in new[] { LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical })
                Write(logger, level);
        }

        Assert.Equal(2 * Enumerable.Range((int)expected, (int)LogLevel.None - (int)expected).Count(), sink.Entries.Count);
        Assert.All(sink.Entries, entry => Assert.True(entry >= expected));
    }

    [Fact]
    public void Production_defaults_suppress_sql_at_every_level_but_keep_information()
    {
        var settings = Settings(false);
        var sink = new RecordingProvider();
        using var services = LoggingServices(settings, sink);
        var factory = services.GetRequiredService<ILoggerFactory>();
        var sql = factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        var application = factory.CreateLogger("Kenny.Core.Test");
        foreach (var level in new[] { LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical })
        {
            Write(sql, level);
            Write(application, level);
        }
        Write(factory.CreateLogger("Microsoft.EntityFrameworkCore.Update"), LogLevel.Error);

        Assert.Equal([LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical], sink.Entries);
    }

    [Fact]
    public void Production_category_rules_can_be_stricter_than_the_global_minimum()
    {
        var settings = Settings(false, new Dictionary<string, string?> { ["Logging:LogLevel:Kenny.Core"] = "Warning" });
        var sink = new RecordingProvider();
        using var services = LoggingServices(settings, sink);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Kenny.Core.Test");
        Write(logger, LogLevel.Information);
        Write(logger, LogLevel.Warning);
        Assert.Equal([LogLevel.Warning], sink.Entries);
    }

    [Fact]
    public void Sql_diagnostics_require_an_explicit_category_override_and_obey_the_minimum()
    {
        var settings = Settings(false, new Dictionary<string, string?>
        {
            ["Kenny:Logging:Level"] = "Warning",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
        });
        var sink = new RecordingProvider();
        using var services = LoggingServices(settings, sink);
        var sql = services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        Write(sql, LogLevel.Information);
        Write(sql, LogLevel.Warning);
        Assert.Equal([LogLevel.Warning], sink.Entries);
    }

    [Fact]
    public void Development_settings_keep_their_existing_floor_and_categories()
    {
        var settings = Settings(true, new Dictionary<string, string?> { ["Kenny:Logging:Level"] = "Trace" });
        var sink = new RecordingProvider();
        using var services = LoggingServices(settings, sink, development: true);
        var factory = services.GetRequiredService<ILoggerFactory>();
        Write(factory.CreateLogger("Kenny.Core.Test"), LogLevel.Trace);
        Write(factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command"), LogLevel.Debug);
        Write(factory.CreateLogger("Microsoft.EntityFrameworkCore.Update"), LogLevel.Trace);
        Assert.Equal([LogLevel.Trace, LogLevel.Debug, LogLevel.Trace], sink.Entries);
        var defaults = Settings(true);
        Assert.Equal(LogLevel.Error, LoggingConfiguration.Resolve(defaults));
        var defaultSink = new RecordingProvider();
        using var defaultServices = LoggingServices(defaults, defaultSink, development: true);
        Write(defaultServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kenny.Core.Test"), LogLevel.Trace);
        Assert.Equal([LogLevel.Trace], defaultSink.Entries);
    }

    [Fact]
    public void Database_configuration_explicitly_disables_sensitive_data_logging()
    {
        var builder = new DbContextOptionsBuilder<KennyDb>().EnableSensitiveDataLogging();
        KennyDb.Configure(builder, "Host=localhost;Database=synthetic;Username=synthetic");
        Assert.False(builder.Options.FindExtension<CoreOptionsExtension>()?.IsSensitiveDataLoggingEnabled);
    }

    [Fact]
    public async Task Production_sql_is_opt_in_and_does_not_log_parameter_values()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var privateValue = "synthetic-private-value";
        var defaults = new RecordingProvider();
        using (var services = LoggingServices(Settings(false), defaults))
        {
            var builder = new DbContextOptionsBuilder<KennyDb>()
                .UseLoggerFactory(services.GetRequiredService<ILoggerFactory>());
            KennyDb.Configure(builder, database.Connection.ConnectionString);
            await using var db = new KennyDb(builder.Options);
            _ = await db.Accounts.AnyAsync(a => a.Username == privateValue, TestContext.Current.CancellationToken);
        }
        Assert.DoesNotContain(defaults.Messages, message => message.Category == "Microsoft.EntityFrameworkCore.Database.Command");

        var diagnostics = new RecordingProvider();
        var settings = Settings(false, new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
        });
        using (var services = LoggingServices(settings, diagnostics))
        {
            var builder = new DbContextOptionsBuilder<KennyDb>()
                .UseLoggerFactory(services.GetRequiredService<ILoggerFactory>());
            KennyDb.Configure(builder, database.Connection.ConnectionString);
            await using var db = new KennyDb(builder.Options);
            _ = await db.Accounts.AnyAsync(a => a.Username == privateValue, TestContext.Current.CancellationToken);
        }
        Assert.Contains(diagnostics.Messages, message => message.Category == "Microsoft.EntityFrameworkCore.Database.Command"
            && message.Text.Contains("SELECT", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics.Messages, message => message.Text.Contains(privateValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sign_in_and_account_logs_do_not_include_credentials_or_usernames()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        const string username = "synthetic-person";
        const string password = "synthetic-password";
        var sink = new RecordingProvider();
        using var services = LoggingServices(Settings(false), sink);
        var factory = services.GetRequiredService<ILoggerFactory>();
        var accounts = new AccountService(database, TimeProvider.System, factory.CreateLogger<AccountService>());
        var signIn = new SignInService(accounts, new SignInThrottle(TimeProvider.System), factory.CreateLogger<SignInService>());
        await accounts.CreateAsync(username, null, password, false, null, TestContext.Current.CancellationToken);
        await signIn.SignInAsync(username, password, "synthetic-client", TestContext.Current.CancellationToken);
        await signIn.SignInAsync("synthetic-unknown", password, "synthetic-client", TestContext.Current.CancellationToken);

        Assert.Contains(sink.Messages, message => message.Text.Contains("signed in", StringComparison.Ordinal));
        Assert.Contains(sink.Messages, message => message.Text.Contains("refused", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Messages, message => message.Text.Contains(username, StringComparison.Ordinal)
            || message.Text.Contains("synthetic-unknown", StringComparison.Ordinal)
            || message.Text.Contains(password, StringComparison.Ordinal));
    }

    static void Write(ILogger logger, LogLevel level) =>
        logger.Log(level, default, "synthetic", null, static (message, _) => message);

    static IConfiguration Settings(bool development, Dictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder().SetBasePath(Path.Combine(AppContext.BaseDirectory, "logging"))
            .AddJsonFile("appsettings.json");
        if (development)
            builder.AddJsonFile("appsettings.Development.json");
        if (overrides is not null)
            builder.AddInMemoryCollection(overrides);
        return builder.Build();
    }

    static ServiceProvider LoggingServices(IConfiguration settings, RecordingProvider sink, bool development = false) =>
        new ServiceCollection().AddLogging(logging =>
        {
            logging.AddConfiguration(settings.GetSection("Logging"));
            logging.AddProvider(sink);
            LoggingConfiguration.Apply(logging, settings, enforceMinimum: !development);
        }).BuildServiceProvider();

    sealed class RecordingProvider : ILoggerProvider
    {
        public List<LogLevel> Entries { get; } = [];
        public List<(string Category, string Text)> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);
        public void Dispose() { }
    }

    sealed class RecordingLogger(RecordingProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
        {
            provider.Entries.Add(logLevel);
            provider.Messages.Add((category, formatter(state, exception)));
        }
    }
}
