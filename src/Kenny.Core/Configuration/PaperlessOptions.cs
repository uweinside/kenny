namespace Kenny.Core.Configuration;

public sealed class PaperlessOptions
{
    /// <summary>Paperless API base address, normally the container inside the Docker network.</summary>
    public string Url { get; set; } = "http://webserver:8000";

    /// <summary>Host header sent to Paperless. <c>localhost</c> is always accepted, also when PAPERLESS_URL limits host names.</summary>
    public string HostHeader { get; set; } = "localhost";

    /// <summary>
    /// File holding the API token of the Paperless user <c>kenny</c>, for the later import; never the token itself. Kenny
    /// starts without it.
    /// </summary>
    public string TokenFile { get; set; } = "/run/secrets/paperless_token";
}
