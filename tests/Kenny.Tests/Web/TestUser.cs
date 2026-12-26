using System.Text.Encodings.Web;
using Kenny.Core.Access;
using Kenny.Web.Access;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Web;

/// <summary>Signs every request in as a synthetic admin, for tests of pages behind the sign-in.</summary>
public sealed class TestUser(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string Username = "tester";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var principal = KennyClaims.Principal(new SignedInUser(42, Username, "Test User", IsAdmin: true, SecurityStamp: "test"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
