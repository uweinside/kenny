using Kenny.Core.Access;
using Microsoft.AspNetCore.Localization;

namespace Kenny.Web.Access;

/// <summary>Uses the language stored in the signed-in account; anonymous requests are left to the next provider, the browser language.</summary>
public sealed class AccountRequestCultureProvider : RequestCultureProvider
{
    public override Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (httpContext.User.Identity?.IsAuthenticated != true)
            return NullProviderCultureResult;
        var language = KennyClaims.Language(httpContext.User);
        return Task.FromResult<ProviderCultureResult?>(new(language, language));
    }
}
