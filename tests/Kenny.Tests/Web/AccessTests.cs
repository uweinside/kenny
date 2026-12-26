using System.Net;
using System.Text.RegularExpressions;
using Kenny.Core.Access;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed partial class AccessTests
{
    static readonly Dictionary<string, string?> Settings = new()
    {
        ["Kenny:Paperless:Url"] = "http://paperless-dev-webserver-1:8000",
        ["Kenny:Ocr:TestDocumentsOnly"] = "true",
    };

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    const string Password = "lange-passphrase-1";

    /// <summary>Kenny with an admin and the account erika, signed in for real through the cookie.</summary>
    static async Task<(KennyWebFactory App, int AdminId, int ErikaId)> AppAsync()
    {
        var app = new KennyWebFactory(Settings, signedIn: false);
        var accounts = app.Services.GetRequiredService<AccountService>();
        var admin = await accounts.CreateAsync("admin", "Admin", "admin-passphrase-1", isAdmin: true, actorId: null, Ct);
        var erika = await accounts.CreateAsync("erika", "Erika Muster", Password, isAdmin: false, actorId: null, Ct);
        return (app, admin.Account!.Id, erika.Account!.Id); // Both were just created.
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/settings/about")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef/pages/1")]
    [InlineData("/jobs/0123456789abcdef0123456789abcdef/document.pdf")]
    public async Task Pages_and_images_need_a_signed_in_user(string path)
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/sign-in?ReturnUrl=", response.Headers.Location?.PathAndQuery ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Job_start_without_sign_in_is_refused()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["scanner"] = "x", ["preset"] = "y" });

        using var response = await client.PostAsync(new Uri("/jobs", UriKind.Relative), form, Ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("/sign-in", response.Headers.Location?.PathAndQuery ?? "/sign-in", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_check_and_sign_in_page_need_no_sign_in()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var health = await client.GetAsync(new Uri("/healthz", UriKind.Relative), Ct);
        var page = await client.GetStringAsync(new Uri("/sign-in", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Contains("Sign in with your Kenny account.", page, StringComparison.Ordinal);
        // The page's scripts and style sheets are not sent to the sign-in either. (Build-generated ones, such as the
        // scoped-CSS bundle, exist only in Development or a published build, so the test host answers them with 500.)
        var assets = Asset().Matches(page).Select(m => m.Groups[1].Value).ToList();
        Assert.Contains(assets, a => a.StartsWith("_framework/blazor.web", StringComparison.Ordinal));
        foreach (var asset in assets)
        {
            using var file = await client.GetAsync(new Uri("/" + asset, UriKind.Relative), Ct);
            Assert.True(file.StatusCode != HttpStatusCode.Redirect, $"{asset} redirects to the sign-in");
        }
    }

    [Fact]
    public async Task Account_signs_in_returns_to_the_page_asked_for_and_signs_out()
    {
        var (app, _, _) = await AppAsync();
        await using var _ = app;
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var signedIn = await SignInAsync(client, "erika", Password, "/?problem=UnknownScanner");

        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.Equal("/?problem=UnknownScanner", Target(signedIn));
        var cookie = Assert.Single(signedIn.Headers.GetValues("Set-Cookie"), c => c.StartsWith("kenny.session=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);

        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("Erika Muster", home, StringComparison.Ordinal);
        Assert.Contains("Sign out", home, StringComparison.Ordinal);

        using var signOut = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Field(home, "__RequestVerificationToken") });
        using var signedOut = await client.PostAsync(new Uri("/sign-out", UriKind.Relative), signOut, Ct);
        Assert.Equal("/sign-in", signedOut.Headers.Location?.OriginalString);
        using var after = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
    }

    [Fact]
    public async Task Wrong_password_shows_the_problem_and_never_writes_the_password_back()
    {
        var (app, _, _) = await AppAsync();
        await using var _ = app;
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await SignInAsync(client, "erika", "falsch-geraten-77");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Kenny did not accept this username and password.", html, StringComparison.Ordinal);
        Assert.Contains("value=\"erika\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("falsch-geraten-77", html, StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith("kenny.session=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Sign_in_page_tells_how_to_create_the_first_account()
    {
        await using var app = new KennyWebFactory(Settings, signedIn: false);
        using var client = app.CreateClient();

        var empty = await client.GetStringAsync(new Uri("/sign-in", UriKind.Relative), Ct);
        await app.Services.GetRequiredService<AccountService>().CreateAsync("erika", null, Password, isAdmin: true, actorId: null, Ct);
        var withAccount = await client.GetStringAsync(new Uri("/sign-in", UriKind.Relative), Ct);

        Assert.Contains("kenny accounts add", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("kenny accounts add", withAccount, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disabling_an_account_ends_its_session_at_the_next_request()
    {
        var (app, adminId, erikaId) = await AppAsync();
        await using var _ = app;
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var signedIn = await SignInAsync(client, "erika", Password);
        using var before = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);

        await app.Services.GetRequiredService<AccountService>().SetDisabledAsync(erikaId, disabled: true, adminId, Ct);
        using var after = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.StartsWith("/sign-in", after.Headers.Location?.PathAndQuery ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changing_ones_password_keeps_this_device_signed_in_and_retires_the_old_one()
    {
        var (app, _, _) = await AppAsync();
        await using var _ = app;
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var signedIn = await SignInAsync(client, "erika", Password);
        var page = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Field(page, "__RequestVerificationToken"),
            ["_handler"] = "account-password",
            ["PasswordForm.Current"] = Password,
            ["PasswordForm.New"] = "neue-passphrase-22",
            ["PasswordForm.Repeat"] = "neue-passphrase-22",
        });
        using var changed = await client.PostAsync(new Uri("/account", UriKind.Relative), form, Ct);
        var html = await changed.Content.ReadAsStringAsync(Ct);
        using var home = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("Password changed.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("neue-passphrase-22", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        using var other = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var old = await SignInAsync(other, "erika", Password);
        Assert.Equal(HttpStatusCode.OK, old.StatusCode); // The page again, with the problem: no redirect.
    }

    [Fact]
    public async Task Account_language_change_renews_the_cookie_and_changes_the_next_page()
    {
        var (app, _, _) = await AppAsync();
        await using var _ = app;
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var signedIn = await SignInAsync(client, "erika", Password);
        var page = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Field(page, "__RequestVerificationToken"),
            ["_handler"] = "account-language",
            ["LanguageForm.Language"] = UiLanguage.German,
        });
        using var changed = await client.PostAsync(new Uri("/account", UriKind.Relative), form, Ct);
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Contains("<html lang=\"de\">", home, StringComparison.Ordinal);
        Assert.Contains("Wie kann Kenny helfen?", home, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_admins_reach_the_accounts_page()
    {
        var (app, _, _) = await AppAsync();
        await using var _ = app;
        using var erika = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var admin = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var a = await SignInAsync(erika, "erika", Password);
        using var b = await SignInAsync(admin, "admin", "admin-passphrase-1");

        using var refused = await erika.GetAsync(new Uri("/settings/accounts", UriKind.Relative), Ct);
        var settings = await erika.GetStringAsync(new Uri("/settings", UriKind.Relative), Ct);
        var page = await admin.GetStringAsync(new Uri("/settings/accounts", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.DoesNotContain("settings/accounts", settings, StringComparison.Ordinal);
        Assert.Contains("Add an account", page, StringComparison.Ordinal);
        Assert.Contains("Erika Muster", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://elsewhere.example/")]
    [InlineData("//elsewhere.example/")]
    [InlineData("/\\elsewhere.example/")]
    public async Task Sign_in_never_redirects_to_another_site(string returnUrl)
    {
        var (app, _, _) = await AppAsync();
        await using var _ = app;
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await SignInAsync(client, "erika", Password, returnUrl);

        Assert.Equal("/", Target(response));
    }

    static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string username, string password, string? returnUrl = null)
    {
        var address = returnUrl is null ? "/sign-in" : "/sign-in?ReturnUrl=" + Uri.EscapeDataString(returnUrl);
        var page = await client.GetStringAsync(new Uri(address, UriKind.Relative), Ct);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Field(page, "__RequestVerificationToken"),
            ["_handler"] = Field(page, "_handler"),
            ["Form.Username"] = username,
            ["Form.Password"] = password,
        });
        return await client.PostAsync(new Uri(address, UriKind.Relative), form, Ct);
    }

    /// <summary>The redirect target on kenny itself; Blazor writes it as an absolute address on the same host.</summary>
    static string Target(HttpResponseMessage response)
    {
        var location = response.Headers.Location ?? throw new InvalidOperationException("No redirect.");
        if (!location.IsAbsoluteUri)
            return location.OriginalString;
        Assert.Equal("localhost", location.Host);
        return location.PathAndQuery;
    }

    static string Field(string html, string name)
    {
        var match = HiddenField().Matches(html).FirstOrDefault(m => m.Groups[1].Value == name);
        return WebUtility.HtmlDecode(match?.Groups[2].Value ?? throw new InvalidOperationException($"No field {name}."));
    }

    [GeneratedRegex("(?:src|href)=\"([^\"/][^\"]*\\.(?:js|css))\"")]
    private static partial Regex Asset();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")]
    private static partial Regex HiddenField();
}
