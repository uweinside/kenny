using Kenny.Core;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Settings;
using Kenny.Web;
using Kenny.Web.Access;
using Kenny.Web.Components;
using Kenny.Web.Endpoints;
using Kenny.Web.Health;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

// Maintenance commands migrate the database, run against it and exit instead of serving. Their arguments are not
// configuration: the command-line provider would otherwise interpret flags as settings.
string? commandName = args is [AccountCommand.Name, ..] ? AccountCommand.Name
    : args is [ArchiveCommand.Name, ..] ? ArchiveCommand.Name
    : args is [DatabaseCommand.Name, ..] ? DatabaseCommand.Name
    : null;
string[]? command = commandName is null ? null : args[1..];
var builder = WebApplication.CreateBuilder(command is null ? args : []);
if (command is not null)
    builder.Logging.AddFilter<ConsoleLoggerProvider>(null, LogLevel.Warning);

// Development: an optional, Git-ignored appsettings.Local.json holds this machine's settings, such as the path to the
// owner's real context.json. It goes right after appsettings.Development.json, so environment variables and the
// command line still override it.
if (builder.Environment.IsDevelopment())
{
    var sources = builder.Configuration.Sources;
    var after = sources.ToList().FindLastIndex(s => s is JsonConfigurationSource { Path: { } path } && path.StartsWith("appsettings", StringComparison.Ordinal));
    sources.Insert(after + 1, new JsonConfigurationSource
    {
        Path = "appsettings.Local.json",
        Optional = true,
        ReloadOnChange = true,
        FileProvider = builder.Environment.ContentRootFileProvider,
    });
}

LoggingConfiguration.Apply(builder.Logging, builder.Configuration, enforceMinimum: !builder.Environment.IsDevelopment());

// Configuration: kenny refuses to start with settings that break the owner's rules (docs/design.md, decision 18).
builder.Services.AddSingleton<IValidateOptions<KennyOptions>, KennyOptionsValidator>();
builder.Services.AddOptions<KennyOptions>()
    .Bind(builder.Configuration.GetSection(KennyOptions.Section))
    .ValidateOnStart();

builder.Services.AddKennyCore();
builder.Services.AddScoped<ResetCircuit>();
builder.Services.Configure<Kenny.Core.Paperless.DevPaperlessImportOptions>(
    builder.Configuration.GetSection(Kenny.Core.Paperless.DevPaperlessImportOptions.Section));
// The database is found from the configuration directly: the options are built from the settings stored in it.
builder.Services.AddSingleton(provider =>
{
    var database = provider.GetRequiredService<IConfiguration>().GetSection(DatabaseOptions.Section).Get<DatabaseOptions>() ?? new DatabaseOptions();
    database.PasswordFile = Path.GetFullPath(HomePath.Expand(database.PasswordFile), provider.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
    return new DatabaseConnection(database);
});
builder.Services.AddSingleton<DateDisplay>();
builder.Services.AddSingleton(BuildInformation.Current);
builder.Services.AddSingleton<Messages>();
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.DefaultRequestCulture = new RequestCulture(UiLanguage.English);
    options.SupportedCultures = options.SupportedUICultures =
    [
        System.Globalization.CultureInfo.GetCultureInfo(UiLanguage.English),
        System.Globalization.CultureInfo.GetCultureInfo(UiLanguage.German),
    ];
    options.RequestCultureProviders = [new AccountRequestCultureProvider(), new AcceptLanguageHeaderRequestCultureProvider()];
});

// Relative job and context paths (as in appsettings.Development.json) are relative to the project, not to the working
// directory; a leading ~/ is the home folder.
builder.Services.PostConfigure<KennyOptions>(options =>
{
    options.Jobs.Folder = Path.GetFullPath(HomePath.Expand(options.Jobs.Folder), builder.Environment.ContentRootPath);
    options.Archive.Folder = Path.GetFullPath(HomePath.Expand(options.Archive.Folder), builder.Environment.ContentRootPath);
    options.Transfer.Folder = Path.GetFullPath(HomePath.Expand(options.Transfer.Folder), builder.Environment.ContentRootPath);
    options.Context.File = Path.GetFullPath(HomePath.Expand(options.Context.File), builder.Environment.ContentRootPath);
    options.SignIn.KeyFolder = Path.GetFullPath(HomePath.Expand(options.SignIn.KeyFolder), builder.Environment.ContentRootPath);
});

// Sign-in with Kenny's own accounts (docs/design.md, "Sign-in and access"): an encrypted cookie whose keys live in a private folder on the
// volume, so a new container keeps the sessions. Every page needs a signed-in user unless it allows anonymous access.
builder.Services.AddDataProtection().SetApplicationName("kenny");
builder.Services.AddOptions<KeyManagementOptions>().Configure<IOptions<KennyOptions>, ILoggerFactory>((keys, kenny, logs) =>
{
    var folder = kenny.Value.SignIn.KeyFolder;
    if (OperatingSystem.IsWindows())
        Directory.CreateDirectory(folder);
    else
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    keys.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(folder), logs);
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
// The session length can change on the settings page; the cookie options are rebuilt after each save.
builder.Services.AddSingleton<IOptionsChangeTokenSource<CookieAuthenticationOptions>>(provider =>
    new SettingsChangeTokenSource<CookieAuthenticationOptions>(provider.GetRequiredService<SettingsStore>(), CookieAuthenticationDefaults.AuthenticationScheme));
builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
    .Configure<IOptionsMonitor<KennyOptions>>((cookie, monitor) =>
    {
        var kenny = monitor.CurrentValue;
        cookie.LoginPath = "/sign-in";
        cookie.AccessDeniedPath = "/sign-in";
        cookie.ExpireTimeSpan = TimeSpan.FromDays(kenny.SignIn.SessionDays);
        cookie.SlidingExpiration = true;
        cookie.Cookie.Name = "kenny.session";
        cookie.Cookie.HttpOnly = true;
        cookie.Cookie.SameSite = SameSiteMode.Lax;
        // HTTPS behind the DSM proxy (forwarded headers make the request secure); plain HTTP on the workstation.
        cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        // Every request checks the account: a new password, a changed admin role or a disabled account ends the session.
        cookie.Events.OnValidatePrincipal = KennyClaims.ValidateAsync;
    });
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddCascadingAuthenticationState();

// /healthz says the process answers; /readyz that it can also reach its database and write its folders.
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"], timeout: TimeSpan.FromSeconds(5))
    .AddCheck<StorageHealthCheck>("storage", tags: ["ready"]);
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddAntiforgery(options => options.HeaderName = "RequestVerificationToken");
builder.Services.Configure<FormOptions>(form => form.MultipartBodyLengthLimit = 1_000_000_000);

// TLS ends at the DSM reverse proxy. The container port is bound to 127.0.0.1 on the NAS,
// so only the proxy can reach it and its forwarded headers are trusted.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();
var startupLogger = app.Logger;
KennyWebLogs.LogHostStarting(
    startupLogger,
    app.Environment.EnvironmentName,
    app.Environment.ContentRootPath,
    app.Environment.ApplicationName);

if (commandName == DatabaseCommand.Name)
{
    return await new DatabaseCommand(app.Services.GetRequiredService<DatabaseStartup>(),
            app.Services.GetRequiredService<DatabaseConnection>(), Console.Out)
        .RunAsync(command!, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
}

// The database is migrated (or, with MigrateOnStartup off, checked) before anything reads it: building the options
// reads the settings from it, before the hosted services start. Kenny refuses to start without it; DatabaseStartup has
// logged why.
DatabaseLease? lease = null;
DatabaseStartResult databaseStart;
try
{
    databaseStart = await app.Services.GetRequiredService<DatabaseStartup>().RunAsync(async cancellationToken =>
        lease = await DatabaseLease.AcquireAsync(
            app.Services.GetRequiredService<DatabaseConnection>(), cancellationToken).ConfigureAwait(false),
        app.Lifetime.ApplicationStopping).ConfigureAwait(false);
}
catch
{
    if (lease is not null)
        await lease.DisposeAsync().ConfigureAwait(false);
    throw;
}
await using var databaseLease = lease;
if (databaseStart != DatabaseStartResult.Ready)
{
    KennyWebLogs.LogDatabaseStartupStopped(startupLogger);
    return 1;
}

if (databaseLease is null)
    throw new InvalidOperationException("The database lease was not acquired.");
app.Services.GetRequiredService<DatabaseLeaseAccessor>().Set(databaseLease);
if (command is null)
{
    try
    {
        if (await app.Services.GetRequiredService<DevelopmentReset>()
            .CompletePendingAsync(databaseLease, app.Lifetime.ApplicationStopping).ConfigureAwait(false))
            KennyWebLogs.LogResetCompleted(app.Logger);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException
        or Microsoft.EntityFrameworkCore.DbUpdateException or Npgsql.NpgsqlException)
    {
        var reason = exception is IOException or UnauthorizedAccessException ? "storage"
            : exception is Npgsql.NpgsqlException or Microsoft.EntityFrameworkCore.DbUpdateException ? "database"
            : "configuration or another process";
        KennyWebLogs.LogResetFailed(app.Logger, reason);
        return 1;
    }
}

if (command is not null)
{
    return commandName switch
    {
        AccountCommand.Name => await new AccountCommand(app.Services.GetRequiredService<AccountService>(), Console.In, Console.Out,
                interactive: !Console.IsInputRedirected).RunAsync(command, app.Lifetime.ApplicationStopping).ConfigureAwait(false),
        ArchiveCommand.Name => await new ArchiveCommand(app.Services.GetRequiredService<DoneJobBackfill>(), Console.Out)
                .RunAsync(command, app.Lifetime.ApplicationStopping).ConfigureAwait(false),
        _ => throw new InvalidOperationException("Unknown maintenance command."),
    };
}

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use(async (context, next) =>
{
    // An export download reads only the finished archive. It can take hours and must not hold up maintenance.
    if (context.Request.Path.StartsWithSegments("/_blazor") || context.Request.Path.StartsWithSegments("/healthz")
        || context.Request.Path.StartsWithSegments("/transfer/exports"))
    {
        await next(context).ConfigureAwait(false);
        return;
    }
    using var operation = await context.RequestServices.GetRequiredService<OperationGate>()
        .EnterAsync(context.RequestAborted).ConfigureAwait(false);
    await next(context).ConfigureAwait(false);
});
app.Use(async (context, next) =>
{
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    try
    {
        await next(context).ConfigureAwait(false);
    }
    finally
    {
        // The container health check asks every few seconds.
        if (!context.Request.Path.StartsWithSegments("/readyz") && !context.Request.Path.StartsWithSegments("/healthz"))
        {
            var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            KennyWebLogs.LogHttpCompleted(
                startupLogger,
                context.Request.Method,
                context.Response.StatusCode,
                elapsed);
        }
    }
});
app.UseAuthentication();
app.UseRequestLocalization();
app.UseAuthorization();
app.UseAntiforgery();

app.MapHealthChecks("/healthz", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/readyz", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
app.MapAccessEndpoints();
app.MapJobEndpoints();
app.MapArchiveEndpoints();
app.MapResearchEndpoints();
app.MapPdfEndpoints();
app.MapTransferEndpoints();
app.MapPwaEndpoints();
app.MapStaticAssets().AllowAnonymous();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

await app.RunAsync().ConfigureAwait(false);
return 0;

static partial class KennyWebLogs
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Kenny host starting: environment {Environment}, content root {ContentRoot}, application {Application}")]
    public static partial void LogHostStarting(ILogger logger, string environment, string contentRoot, string? application);

    [LoggerMessage(Level = LogLevel.Error, Message = "Kenny host stopped during database startup")]
    public static partial void LogDatabaseStartupStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Development document reset failed ({Reason}); Kenny will not start")]
    public static partial void LogResetFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Development document reset completed")]
    public static partial void LogResetCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "HTTP {Method} completed with {StatusCode} in {ElapsedMs} ms")]
    public static partial void LogHttpCompleted(ILogger logger, string method, int statusCode, long elapsedMs);
}
