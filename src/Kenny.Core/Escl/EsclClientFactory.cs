using Kenny.Core.Configuration;

namespace Kenny.Core.Escl;

/// <summary>Creates an <see cref="EsclClient"/> for a configured scanner.</summary>
public sealed class EsclClientFactory(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "escl";

    public EsclClient Create(ScannerOptions scanner)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        var http = httpClientFactory.CreateClient(HttpClientName);
        http.BaseAddress = new Uri(scanner.Url);
        return new EsclClient(http, scanner.EsclRoot);
    }
}
