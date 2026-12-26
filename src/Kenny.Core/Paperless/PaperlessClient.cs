using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Paperless;

/// <summary>
/// The Paperless REST API, read only: with the token of the user <c>kenny</c>, the reads the later one-time import needs
/// (labels, custom fields, documents). Kenny no longer writes to
/// Paperless (docs/design.md, decision 24; docs/paperless-import-notes.md). Reads are retried on server errors and
/// timeouts unless the caller says otherwise. Logs paths without query, status codes and counts, never document
/// content or the token.
/// </summary>
public sealed partial class PaperlessClient(
    HttpClient http,
    PaperlessToken token,
    IOptionsMonitor<KennyOptions> options,
    PaperlessTimings timings,
    Random random,
    TimeProvider time,
    ILogger<PaperlessClient> logger)
{
    // The API version OmNom uses against the same Paperless.
    const string Accept = "application/json; version=10";
    const int PageSize = 1000;

    /// <param name="kind">Correspondents, document types, tags or storage paths.</param>
    /// <param name="retry">False when a person waits and should not wait a minute for a Paperless that is down.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    public Task<PaperlessResult<IReadOnlyList<PaperlessLabel>>> LabelsAsync(LabelKind kind, bool retry, CancellationToken cancellationToken)
    {
        var fields = kind == LabelKind.Tag ? "id,name,parent" : "id,name";
        return ReadPagesAsync(PathOf(kind), fields, item =>
            Id(item["id"]) is { } id && Str(item["name"]) is { } name
                && TryOptionalId(item, "parent", out var parent, required: kind == LabelKind.Tag)
                ? new PaperlessLabel(id, name, parent) : null, item => item.Id, retry, cancellationToken);
    }

    public Task<PaperlessResult<IReadOnlyList<PaperlessCustomField>>> CustomFieldsAsync(bool retry, CancellationToken cancellationToken) =>
        ReadPagesAsync("custom_fields", "id,name,data_type", item =>
            Id(item["id"]) is { } id && Str(item["name"]) is { } name && Str(item["data_type"]) is { Length: > 0 } type
                ? new PaperlessCustomField(id, name, type) : null, item => item.Id, retry, cancellationToken);

    async Task<PaperlessResult<IReadOnlyList<T>>> ReadPagesAsync<T>(
        string collection, string fields, Func<JsonObject, T?> parse, Func<T, int> idOf, bool retry, CancellationToken cancellationToken)
        where T : class
    {
        var path = $"api/{collection}/";
        var all = new List<T>();
        var ids = new HashSet<int>();
        int? count = null;
        for (var page = 1; ; page++)
        {
            var result = await SendAsync(() => Get($"{path}?page_size={PageSize}&page={page}&ordering=id&fields={fields}"),
                body => body as JsonObject, timings.RequestTimeout, retry, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                return result.As<IReadOnlyList<T>>();
            if (result.Value is not { } body || Int(body["count"]) is not (>= 0 and var reportedCount)
                || !body.ContainsKey("next") || body["results"] is not JsonArray items)
                return ReadFailure<IReadOnlyList<T>>(collection, PaperlessProblem.InvalidResponse, result.Status);
            count ??= reportedCount;
            if (reportedCount != count)
                return ReadFailure<IReadOnlyList<T>>(collection, PaperlessProblem.InconsistentSource, result.Status);
            foreach (var item in items)
            {
                if (item is not JsonObject row || parse(row) is not { } value)
                    return ReadFailure<IReadOnlyList<T>>(collection, PaperlessProblem.InvalidResponse, result.Status);
                if (!ids.Add(idOf(value)))
                    return ReadFailure<IReadOnlyList<T>>(collection, PaperlessProblem.InconsistentSource, result.Status);
                all.Add(value);
            }
            if (body["next"] is null)
                return all.Count == count ? PaperlessResult.Ok<IReadOnlyList<T>>(all)
                    : ReadFailure<IReadOnlyList<T>>(collection, PaperlessProblem.IncompleteInventory, result.Status);
            // Validate progress without sending the token to an address from the response.
            if (all.Count >= count || items.Count == 0 || !IsNextPage(path, body["next"], page + 1))
                return ReadFailure<IReadOnlyList<T>>(collection, PaperlessProblem.InconsistentSource, result.Status);
        }
    }

    bool IsNextPage(string path, JsonNode? next, int page) =>
        Str(next) is { Length: > 0 } link && http.BaseAddress is { } address
        && Uri.TryCreate(new Uri(address, path), link, out var uri)
        && string.Equals(uri.AbsolutePath, new Uri(address, path).AbsolutePath, StringComparison.Ordinal)
        && string.Equals(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"], page.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>A document's metadata, notes and, when asked for, its full text.</summary>
    public Task<PaperlessResult<PaperlessDocument>> DocumentAsync(int id, bool withContent, CancellationToken cancellationToken)
    {
        var fields = "id,title,created,correspondent,document_type,storage_path,tags,owner,custom_fields,notes" + (withContent ? ",content" : "");
        return SendAsync(() => Get($"api/documents/{id}/?fields={fields}"), node => ParseDocument(node, id, withContent),
            timings.RequestTimeout, retry: true, cancellationToken);
    }

    static PaperlessDocument? ParseDocument(JsonNode? node, int id, bool withContent)
    {
        if (node is not JsonObject d || Id(d["id"]) != id || Str(d["title"]) is not { } title
            || !d.ContainsKey("created") || (d["created"] is not null && Str(d["created"]) is null)
            || !TryOptionalId(d, "correspondent", out var correspondent)
            || !TryOptionalId(d, "document_type", out var type)
            || !TryOptionalId(d, "storage_path", out var storagePath)
            || !TryOptionalId(d, "owner", out var owner)
            || d["tags"] is not JsonArray tags || d["custom_fields"] is not JsonArray fields || d["notes"] is not JsonArray notes)
            return null;

        var content = withContent ? Str(d["content"]) : null;
        if (withContent && content is null)
            return null;
        var tagIds = tags.Select(Id).OfType<int>().Distinct().ToArray();
        if (tagIds.Length != tags.Count)
            return null;
        var values = new List<PaperlessFieldValue>();
        var fieldIds = new HashSet<int>();
        foreach (var field in fields)
        {
            if (field is not JsonObject f || Id(f["field"]) is not { } fieldId || !fieldIds.Add(fieldId) || !f.ContainsKey("value"))
                return null;
            values.Add(new PaperlessFieldValue(fieldId, f["value"]?.DeepClone()));
        }
        var noteTexts = notes.OfType<JsonObject>().Select(n => Str(n["note"])).OfType<string>().ToArray();
        return noteTexts.Length == notes.Count
            ? new PaperlessDocument(id, title, Str(d["created"]), correspondent, type, tagIds, owner, values, noteTexts, content, storagePath)
            : null;
    }

    Task<PaperlessResult<T>> SendAsync<T>(Func<HttpRequestMessage> create, Func<JsonNode?, T?> parse, TimeSpan timeout, bool retry, CancellationToken cancellationToken) =>
        SendAsync(create, async (body, ct) =>
        {
            using var stream = await body.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return parse(await JsonNode.ParseAsync(stream, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false },
                cancellationToken: ct).ConfigureAwait(false));
        }, timeout, retry, cancellationToken);

    async Task<PaperlessResult<T>> SendAsync<T>(Func<HttpRequestMessage> create, Func<HttpContent, CancellationToken, Task<T?>> parse, TimeSpan timeout, bool retry, CancellationToken cancellationToken)
    {
        var apiToken = await token.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (apiToken is null)
            return PaperlessResult.Fail<T>(PaperlessProblem.NoToken);
        var authorization = new AuthenticationHeaderValue("Token", apiToken);
        var attempts = retry ? timings.Attempts : 1;
        var result = PaperlessResult.Fail<T>(PaperlessProblem.Unreachable);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            using var request = create();
            request.Headers.Authorization = authorization;
            request.Headers.Accept.ParseAdd(Accept);
            var host = options.CurrentValue.Paperless.HostHeader;
            if (!string.IsNullOrWhiteSpace(host))
                request.Headers.Host = host;
            var path = request.RequestUri?.OriginalString.Split('?')[0] ?? "";
            try
            {
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timer.CancelAfter(timeout);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                LogAnswer(request.Method.Method, path, code, attempt);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    try
                    {
                        return await parse(response.Content, timer.Token).ConfigureAwait(false) is { } value
                            ? PaperlessResult.Ok(value, code) : ReadFailure<T>(path, PaperlessProblem.InvalidResponse, code);
                    }
                    catch (JsonException)
                    {
                        return ReadFailure<T>(path, PaperlessProblem.InvalidResponse, code);
                    }
                }
                result = PaperlessResult.Fail<T>(Problem(response.StatusCode), code);
                if ((int)response.StatusCode < 500)
                    return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                LogUnreachable(request.Method.Method, path, "Timeout", attempt);
                result = PaperlessResult.Fail<T>(PaperlessProblem.Unreachable);
            }
            catch (HttpRequestException ex)
            {
                LogUnreachable(request.Method.Method, path, ex.HttpRequestError.ToString(), attempt);
                result = PaperlessResult.Fail<T>(PaperlessProblem.Unreachable);
            }
            catch (IOException)
            {
                LogUnreachable(request.Method.Method, path, "Response stream", attempt);
                result = PaperlessResult.Fail<T>(PaperlessProblem.Unreachable);
            }
            if (attempt < attempts)
                await Task.Delay(Delay(attempt), time, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    TimeSpan Delay(int attempt)
    {
        var delay = timings.RetryDelay * Math.Pow(2, attempt - 1);
        return delay + (timings.RetryDelay / 2 * random.NextDouble());
    }

    static HttpRequestMessage Request(HttpMethod method, string path) => new(method, new Uri(path, UriKind.Relative));

    static HttpRequestMessage Get(string path) => Request(HttpMethod.Get, path);

    static string PathOf(LabelKind kind) => kind switch
    {
        LabelKind.Correspondent => "correspondents",
        LabelKind.DocumentType => "document_types",
        LabelKind.Tag => "tags",
        LabelKind.StoragePath => "storage_paths",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    static PaperlessProblem Problem(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => PaperlessProblem.Unauthorized,
        HttpStatusCode.Forbidden => PaperlessProblem.Forbidden,
        HttpStatusCode.NotFound => PaperlessProblem.NotFound,
        >= HttpStatusCode.InternalServerError => PaperlessProblem.ServerError,
        _ => PaperlessProblem.Rejected,
    };

    static int? Int(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.Number => node.AsValue().TryGetValue<int>(out var n) ? n : null,
        JsonValueKind.String => int.TryParse((string?)node, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null,
        _ => null,
    };

    static string? Str(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? (string?)node : null;

    static int? Id(JsonNode? node) => Int(node) is > 0 and var id ? id : null;

    static bool TryOptionalId(JsonObject row, string field, out int? id, bool required = true)
    {
        var present = row.TryGetPropertyValue(field, out var value);
        id = Id(value);
        return present ? value is null || id is not null : !required;
    }

    PaperlessResult<T> ReadFailure<T>(string scope, PaperlessProblem problem, int status = 200)
    {
        LogReadFailure(scope, problem);
        return PaperlessResult.Fail<T>(problem, status);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Paperless read check failed for {Scope}: {Problem}")]
    partial void LogReadFailure(string scope, PaperlessProblem problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Paperless {Method} {Path}: HTTP {StatusCode} (attempt {Attempt})")]
    partial void LogAnswer(string method, string path, int statusCode, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Paperless {Method} {Path}: no answer ({Error}, attempt {Attempt})")]
    partial void LogUnreachable(string method, string path, string error, int attempt);
}
