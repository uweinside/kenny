using System.Globalization;
using System.Security.Claims;
using Kenny.Core.Access;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Kenny.Web.Access;

/// <summary>
/// The claims in Kenny's sign-in cookie: account ID, username, display name, UI language, the admin role and the
/// account's security stamp, nothing else (docs/design.md, "Sign-in and access"). The cookie is encrypted with the data
/// protection keys.
/// </summary>
public static class KennyClaims
{
    /// <summary>The role of accounts that may manage accounts.</summary>
    public const string AdminRole = "admin";

    /// <summary>Compared with the account's stamp on every request, so a new password or a disabled account ends the session.</summary>
    public const string StampClaim = "kenny:stamp";

    /// <summary>The account's supported web UI language.</summary>
    public const string LanguageClaim = "kenny:language";

    public static ClaimsPrincipal Principal(SignedInUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.GivenName, user.DisplayName),
            new(LanguageClaim, user.Language),
            new(StampClaim, user.SecurityStamp),
        };
        if (user.IsAdmin)
            claims.Add(new Claim(ClaimTypes.Role, AdminRole));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    /// <summary>The signed-in account's ID, or null for a principal without one (such as a cookie from before decision 25).</summary>
    public static int? AccountId(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    public static string DisplayName(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.FindFirstValue(ClaimTypes.GivenName) ?? user.Identity?.Name ?? "";
    }

    /// <summary>The supported UI language in the session, or English for a cookie from before localization.</summary>
    public static string Language(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var language = user.FindFirstValue(LanguageClaim);
        return language is UiLanguage.English or UiLanguage.German ? language : UiLanguage.English;
    }

    /// <summary>The authenticated account claims as Kenny's internal session contract.</summary>
    public static SignedInUser? SignedIn(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var id = AccountId(user);
        var name = user.Identity?.Name;
        var stamp = user.FindFirstValue(StampClaim);
        return id is null || string.IsNullOrEmpty(name) || stamp is null
            ? null
            : new SignedInUser(id.Value, name, DisplayName(user), user.IsInRole(AdminRole), stamp, Language(user));
    }

    /// <summary>
    /// Checks the cookie against the account on every request: a session whose account is gone or disabled, or whose stamp
    /// changed, ends; a changed display name is taken over.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var principal = context.Principal;
        var stamp = principal?.FindFirstValue(StampClaim);
        var id = principal is null ? null : AccountId(principal);
        var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
        var current = id is { } accountId && stamp is not null
            ? await accounts.CurrentAsync(accountId, stamp, context.HttpContext.RequestAborted).ConfigureAwait(false)
            : null;
        if (current is null)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
            return;
        }
        if (!string.Equals(current.DisplayName, DisplayName(principal!), StringComparison.Ordinal)
            || !string.Equals(current.Language, Language(principal!), StringComparison.Ordinal)) // current is null without a principal.
        {
            context.ReplacePrincipal(Principal(current));
            context.ShouldRenew = true;
        }
    }

    /// <summary>The return address after sign-in, if it stays on kenny; otherwise the home page.</summary>
    public static string LocalReturnUrl(string? url) =>
        url is ['/', ..] && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal)
            ? url
            : "/";
}
