using Kenny.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Paperless;

/// <summary>Reads the API token of the Paperless user <c>kenny</c> from its file at each use. The token is never logged.</summary>
public sealed class PaperlessToken(IOptionsMonitor<KennyOptions> options)
{
    public async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        var file = HomePath.Expand(options.CurrentValue.Paperless.TokenFile);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return null;
        var token = (await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false)).Trim();
        return token.Length == 0 ? null : token;
    }
}
