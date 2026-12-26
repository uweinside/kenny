using Kenny.Core.Escl;
using Kenny.Core.Paperless;
using Kenny.Tests.Data;
using Kenny.Tests.Escl;
using Kenny.Tests.Paperless;
using Kenny.Web.Components;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

/// <summary>
/// kenny in memory with settings from the test. The environment "Testing" keeps appsettings.Development.json out.
/// With a <see cref="FakeScannerFactory"/>, eSCL requests go to the in-memory fake scanner.
/// Jobs live in a temporary folder and the data in a database of its own (skipped without Docker); both are deleted afterwards.
/// With <paramref name="signedIn"/> every request is signed in as <see cref="TestUser"/>; without it the real cookie
/// sign-in applies, with the accounts a test creates.
/// </summary>
public sealed class KennyWebFactory(
    IReadOnlyDictionary<string, string?> settings,
    FakeScannerFactory? scanner = null,
    bool signedIn = true,
    string environment = "Testing",
    FakePaperless? paperless = null) : WebApplicationFactory<App>
{
    readonly TempFolder _data = new();
    readonly TestDatabase _database = PostgresFixture.Instance.CreateDatabase();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment(environment);
        builder.UseSetting("Kenny:Jobs:Folder", Path.Combine(_data.Path, "jobs"));
        builder.UseSetting("Kenny:Archive:Folder", Path.Combine(_data.Path, "archive"));
        builder.UseSetting("Kenny:Transfer:Folder", Path.Combine(_data.Path, "transfer"));
        builder.UseSetting("Kenny:SignIn:KeyFolder", Path.Combine(_data.Path, "keys"));
        foreach (var (key, value) in _database.Settings)
            builder.UseSetting(key, value);
        // kenny refuses to start without a valid context.json.
        builder.UseSetting("Kenny:Context:File", Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json"));
        foreach (var (key, value) in settings)
            builder.UseSetting(key, value);

        if (signedIn)
        {
            builder.ConfigureTestServices(services => services
                .AddAuthentication(o => o.DefaultScheme = TestUser.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestUser>(TestUser.SchemeName, _ => { }));
        }

        if (scanner is not null)
        {
            builder.ConfigureTestServices(services => services
                .AddHttpClient(EsclClientFactory.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => scanner.Server.CreateHandler()));
        }
        if (paperless is not null)
        {
            builder.ConfigureTestServices(services => services
                .AddHttpClient<PaperlessClient>()
                .ConfigurePrimaryHttpMessageHandler(() => paperless));
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _database.Dispose();
        _data.Dispose();
    }
}
