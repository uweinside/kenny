using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kenny.Core.Paperless;

namespace Kenny.Tests.Paperless;

/// <summary>
/// An in-process Paperless with state (labels, custom fields, documents), as an HTTP handler for Kenny's read-only
/// Paperless client: the reads the later import needs. Synthetic data only.
/// </summary>
public sealed class FakePaperless : HttpMessageHandler
{
    public const string Token = "test-token";
    public const int KennyUserId = 7;

    readonly Lock _lock = new();
    int _nextId = 100;

    public List<Label> Correspondents { get; } = [];
    public List<Label> DocumentTypes { get; } = [];
    public List<Label> Tags { get; } = [];
    public List<Label> StoragePaths { get; } = [];
    public List<CustomField> CustomFields { get; } = [];
    public List<Document> Documents { get; } = [];

    /// <summary>Every request as "METHOD path" (without query), in order.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>The token Paperless accepts.</summary>
    public string AcceptedToken { get; set; } = Token;

    public int PageSize { get; set; } = 1000;
    public HashSet<int> HiddenDocuments { get; } = [];
    public Func<string, HttpStatusCode?>? ReadFailure { get; set; }
    public Action<string, int, JsonObject>? ChangeResponse { get; set; }

    public int Count(string request) => Requests.Count(r => r == request);

    public Label AddLabel(List<Label> list, string name, int? parent = null)
    {
        var label = new Label(NextId(), name, parent);
        list.Add(label);
        return label;
    }

    public CustomField AddField(string name, string dataType)
    {
        var field = new CustomField(NextId(), name, dataType);
        CustomFields.Add(field);
        return field;
    }

    public Document AddDocument(string title)
    {
        var document = new Document { Id = NextId(), Title = title, Owner = KennyUserId, Content = "Synthetischer Text" };
        Documents.Add(document);
        return document;
    }

    /// <summary>The synthetic exporter sees stored state, including objects hidden from REST.</summary>
    public PaperlessCoverageSource Export() => new(
        Documents.Select(d => new PaperlessCoverageDocument(
            new PaperlessDocument(d.Id, d.Title, d.Created, d.Correspondent, d.DocumentType, d.Tags.ToArray(), d.Owner,
                d.Fields.Select(f => new PaperlessFieldValue(f.Key, f.Value?.DeepClone())).ToArray(),
                d.Notes.ToArray(), d.Content, d.StoragePath),
            Convert.ToHexString(SHA256.HashData(d.Original)))).ToArray(),
        Labels(Correspondents), Labels(DocumentTypes), Labels(Tags), Labels(StoragePaths),
        CustomFields.Select(f => new PaperlessCustomField(f.Id, f.Name, f.DataType)).ToArray());

    static PaperlessLabel[] Labels(List<Label> labels) => labels.Select(l => new PaperlessLabel(l.Id, l.Name, l.Parent)).ToArray();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("No address.");
        var path = uri.AbsolutePath.Trim('/');
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        lock (_lock)
        {
            Requests.Add($"{request.Method.Method} {path}");
            if (request.Headers.Authorization?.ToString() != "Token " + AcceptedToken)
                return Task.FromResult(Json(HttpStatusCode.Unauthorized, new JsonObject { ["detail"] = "Invalid token." }));
            if (ReadFailure?.Invoke(path) is { } failure)
                return Task.FromResult(Json(failure, new JsonObject()));
            return Task.FromResult(Handle(request.Method, path, query));
        }
    }

    HttpResponseMessage Handle(HttpMethod method, string path, System.Collections.Specialized.NameValueCollection query)
    {
        var parts = path.Split('/');
        var page = int.TryParse(query["page"], CultureInfo.InvariantCulture, out var requestedPage) ? requestedPage : 1;
        if (method == HttpMethod.Get && parts is ["api", "correspondents" or "document_types" or "tags" or "storage_paths"])
            return Page(path, page, List(parts[1]).Select(l => new JsonObject { ["id"] = l.Id, ["name"] = l.Name, ["parent"] = l.Parent }));
        if (method == HttpMethod.Get && parts is ["api", "custom_fields"])
            return Page(path, page, CustomFields.Select(f => new JsonObject { ["id"] = f.Id, ["name"] = f.Name, ["data_type"] = f.DataType }));
        if (method == HttpMethod.Get && parts is ["api", "documents"])
            return Page(path, page, Documents.Where(d => !HiddenDocuments.Contains(d.Id)).Select(d => new JsonObject { ["id"] = d.Id }));
        if (method == HttpMethod.Get && parts is ["api", "documents", var idText] && int.TryParse(idText, CultureInfo.InvariantCulture, out var id))
        {
            var document = VisibleDocument(id);
            return document is null
                ? Json(HttpStatusCode.NotFound, new JsonObject())
                : Answer(path, page, document.ToJson((query["fields"] ?? "").Split(',').Contains("content")));
        }
        if (method == HttpMethod.Get && parts is ["api", "documents", var downloadId, "download"]
            && int.TryParse(downloadId, CultureInfo.InvariantCulture, out var originalId)
            && VisibleDocument(originalId) is { } original)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(query["original"] == "true" ? original.Original : original.Archive),
            };
        }
        return Json(HttpStatusCode.NotFound, new JsonObject { ["detail"] = "Not found." });
    }

    List<Label> List(string kind) => kind switch
    {
        "correspondents" => Correspondents,
        "document_types" => DocumentTypes,
        "storage_paths" => StoragePaths,
        _ => Tags,
    };

    Document? VisibleDocument(int id) => HiddenDocuments.Contains(id) ? null : Documents.FirstOrDefault(d => d.Id == id);

    int NextId() => ++_nextId;

    HttpResponseMessage Page(string path, int page, IEnumerable<JsonObject> items)
    {
        var all = items.ToArray();
        var results = new JsonArray(all.Skip((page - 1) * PageSize).Take(PageSize).ToArray());
        var next = page * PageSize < all.Length ? $"/{path}/?page={page + 1}" : null;
        return Answer(path, page, new JsonObject { ["count"] = all.Length, ["next"] = next, ["results"] = results });
    }

    HttpResponseMessage Answer(string path, int page, JsonObject body)
    {
        ChangeResponse?.Invoke(path, page, body);
        return Json(HttpStatusCode.OK, body);
    }

    static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public sealed record Label(int Id, string Name, int? Parent);

    public sealed record CustomField(int Id, string Name, string DataType);

    public sealed class Document
    {
        public int Id { get; init; }
        public string Title { get; set; } = "";
        public string? Created { get; set; } = "2026-12-19";
        public int? Correspondent { get; set; }
        public int? DocumentType { get; set; }
        public int? StoragePath { get; set; }
        public List<int> Tags { get; } = [];
        public int? Owner { get; set; }
        public Dictionary<int, JsonNode?> Fields { get; } = [];
        public List<string> Notes { get; } = [];
        public string Content { get; set; } = "";
        public byte[] Original { get; set; } = "synthetic original"u8.ToArray();
        public byte[] Archive { get; } = "synthetic derivative"u8.ToArray();

        public string? Field(int id) => Fields.TryGetValue(id, out var value) ? value?.ToString() : null;

        public JsonObject ToJson(bool withContent)
        {
            var json = new JsonObject
            {
                ["id"] = Id,
                ["title"] = Title,
                ["created"] = Created,
                ["correspondent"] = Correspondent,
                ["document_type"] = DocumentType,
                ["storage_path"] = StoragePath,
                ["tags"] = new JsonArray(Tags.Select(t => (JsonNode)t).ToArray()),
                ["owner"] = Owner,
                ["custom_fields"] = new JsonArray(Fields.Select(f => (JsonNode)new JsonObject { ["field"] = f.Key, ["value"] = f.Value?.DeepClone() }).ToArray()),
                ["notes"] = new JsonArray(Notes.Select((n, i) => (JsonNode)new JsonObject { ["id"] = i + 1, ["note"] = n }).ToArray()),
            };
            if (withContent)
                json["content"] = Content;
            return json;
        }
    }
}
