using Kenny.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ocr;

/// <summary>Reads the Mistral API key from its file at each use, so a new key needs no restart. The key is never logged.</summary>
public sealed class MistralKey(IOptionsMonitor<KennyOptions> options)
{
    public async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        var file = HomePath.Expand(options.CurrentValue.Mistral.KeyFile);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return null;
        var key = (await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false)).Trim();
        return key.Length == 0 ? null : key;
    }
}
