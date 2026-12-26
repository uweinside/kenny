using System.Net;
using System.Text;

namespace Kenny.Core.Escl;

/// <summary>
/// eSCL client for one scanner. The <see cref="HttpClient"/> carries the scanner's base address;
/// <paramref name="esclRoot"/> is the path of the eSCL service, normally <c>/eSCL</c>.
/// A request that runs out of time throws <see cref="TimeoutException"/>; an unreachable scanner throws <see cref="HttpRequestException"/>.
/// </summary>
public sealed class EsclClient(HttpClient http, string esclRoot = "/eSCL")
{
    /// <summary>Time allowed for status, capabilities, starting and cancelling a job.</summary>
    public static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Time allowed for <c>NextDocument</c>: the HP holds the request open until the page is read
    /// (5.7 s at 300 dpi), so higher resolutions need much longer.
    /// </summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(90);

    readonly string _root = "/" + esclRoot.Trim('/');

    public Task<ScannerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
        WithTimeout(ShortTimeout, async ct => EsclParser.ParseCapabilities(
            await http.GetStringAsync(Relative("/ScannerCapabilities"), ct).ConfigureAwait(false)), cancellationToken);

    public Task<ScannerStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        WithTimeout(ShortTimeout, async ct => EsclParser.ParseStatus(
            await http.GetStringAsync(Relative("/ScannerStatus"), ct).ConfigureAwait(false)), cancellationToken);

    /// <summary>Starts a scan job (<c>POST ScanJobs</c>). The job address is accepted only on the scanner's own host.</summary>
    public Task<ScanStart> StartJobAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithTimeout(ShortTimeout, ct => StartJobCoreAsync(request, ct), cancellationToken);
    }

    async Task<ScanStart> StartJobCoreAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        using var content = new StringContent(request.ToXml(), Encoding.UTF8, "text/xml");
        using var response = await http.PostAsync(Relative("/ScanJobs"), content, cancellationToken).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        return response.StatusCode switch
        {
            HttpStatusCode.Created => JobAddress(response.Headers.Location) is { } job
                ? new ScanStart(job, null, code)
                : new ScanStart(null, ScanStartProblem.NoJobAddress, code),
            HttpStatusCode.ServiceUnavailable => new ScanStart(null, ScanStartProblem.Busy, code),
            HttpStatusCode.Conflict => new ScanStart(null, ScanStartProblem.Conflict, code),
            _ => new ScanStart(null, ScanStartProblem.Refused, code),
        };
    }

    /// <summary>Asks for the next page of a job.</summary>
    public Task<NextDocument> NextDocumentAsync(Uri job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        return WithTimeout(PageTimeout, ct => NextDocumentCoreAsync(job, ct), cancellationToken);
    }

    async Task<NextDocument> NextDocumentCoreAsync(Uri job, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(job.AbsoluteUri.TrimEnd('/') + "/NextDocument"), cancellationToken).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                return new NextDocument(NextDocumentKind.Page, data, response.Content.Headers.ContentType?.MediaType, code);
            case HttpStatusCode.NotFound:
                return new NextDocument(NextDocumentKind.Done, null, null, code);
            case HttpStatusCode.ServiceUnavailable:
                return new NextDocument(NextDocumentKind.NotReady, null, null, code);
            case HttpStatusCode.Gone:
                return new NextDocument(NextDocumentKind.Gone, null, null, code);
            default:
                return new NextDocument(NextDocumentKind.Failed, null, null, code);
        }
    }

    /// <summary>Cancels a job (<c>DELETE</c>). Returns false when the scanner refused or the job no longer exists.</summary>
    public Task<bool> CancelJobAsync(Uri job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        return WithTimeout(ShortTimeout, async ct =>
        {
            using var response = await http.DeleteAsync(job, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }, cancellationToken);
    }

    // HttpClient.Timeout is one value for all requests; these need two, so each call gets its own.
    static async Task<T> WithTimeout<T>(TimeSpan timeout, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            return await call(timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The scanner did not answer within {timeout.TotalSeconds} s.", ex);
        }
    }

    Uri Relative(string path) => new(_root + path, UriKind.Relative);

    // The Location header may be absolute (HP sends http://<ip>:80/eSCL/ScanJobs/<id>) or relative.
    // An absolute address on another host is not followed: kenny only talks to the configured scanner.
    Uri? JobAddress(Uri? location)
    {
        if (location is null || http.BaseAddress is null)
            return null;
        var job = location.IsAbsoluteUri ? location : new Uri(http.BaseAddress, location);
        var sameHost = Uri.Compare(job, http.BaseAddress, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
        return sameHost ? job : null;
    }
}
