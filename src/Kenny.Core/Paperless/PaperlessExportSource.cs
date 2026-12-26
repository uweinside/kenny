using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kenny.Core.Paperless;

/// <summary>Reads an unsplit Paperless directory export without modifying it.</summary>
public sealed class PaperlessExportSource : IPaperlessImportSource
{
    readonly string _root;
    readonly PaperlessCoverageSource _export;
    readonly Dictionary<int, (string Path, string MediaType)> _originals;

    PaperlessExportSource(string root, PaperlessCoverageSource export,
        Dictionary<int, (string Path, string MediaType)> originals)
    {
        _root = root;
        _export = export;
        _originals = originals;
    }

    /// <summary>Projects the export manifest and hashes the exported originals.</summary>
    public static async Task<PaperlessExportSource> ReadAsync(string folder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        CheckDirectory(root);
        await using var manifest = OpenFile(root, "manifest.json");
        var rows = await JsonNode.ParseAsync(manifest, documentOptions: new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
        }, cancellationToken: cancellationToken).ConfigureAwait(false) as JsonArray
            ?? throw new InvalidDataException("Invalid Paperless export manifest.");
        var byModel = rows.Select(row => row as JsonObject
                ?? throw new InvalidDataException("Invalid Paperless export record."))
            .GroupBy(row => Text(row, "model"), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

        JsonObject[] Records(string model) => byModel.GetValueOrDefault("documents." + model) ?? [];
        var documentRows = Records("document");
        var documentIds = documentRows.Select(Id).ToArray();
        if (documentIds.Distinct().Count() != documentIds.Length)
            throw new InvalidDataException("An exported document ID is duplicated.");
        var deletedDocuments = documentRows.Where(IsDeleted).Select(Id).ToHashSet();
        PaperlessLabel[] Labels(string model, bool parent = false) => Records(model)
            .Select(row => new PaperlessLabel(Id(row), Text(Fields(row), "name"),
                parent ? OptionalId(Fields(row), "tn_parent") : null)).ToArray();

        var fields = Records("customfield").Select(row =>
            new PaperlessCustomField(Id(row), Text(Fields(row), "name"), Text(Fields(row), "data_type"))).ToArray();
        var types = fields.ToDictionary(field => field.Id, field => field.DataType);
        var values = new Dictionary<int, List<PaperlessFieldValue>>();
        foreach (var row in Records("customfieldinstance").Where(row => !IsDeleted(row)))
        {
            var data = Fields(row);
            var documentId = RequiredId(data, "document");
            if (deletedDocuments.Contains(documentId))
                continue;
            var fieldId = RequiredId(data, "field");
            if (!types.TryGetValue(fieldId, out var type))
                throw new InvalidDataException("An exported custom field definition is missing.");
            var key = type switch
            {
                "string" => "value_text",
                "url" => "value_url",
                "date" => "value_date",
                "boolean" => "value_bool",
                "integer" => "value_int",
                "float" => "value_float",
                "monetary" => "value_monetary",
                "documentlink" => "value_document_ids",
                "select" => "value_select",
                "longtext" => "value_long_text",
                _ => throw new InvalidDataException("An exported custom field type is unsupported."),
            };
            if (!data.TryGetPropertyValue(key, out var value))
                throw new InvalidDataException("An exported custom field value is missing.");
            if (!values.TryGetValue(documentId, out var list))
                values.Add(documentId, list = []);
            list.Add(new PaperlessFieldValue(fieldId, value?.DeepClone()));
        }

        var notes = new Dictionary<int, List<string>>();
        foreach (var row in Records("note").Where(row => !IsDeleted(row)).OrderBy(Id))
        {
            var data = Fields(row);
            var documentId = RequiredId(data, "document");
            if (deletedDocuments.Contains(documentId))
                continue;
            if (!notes.TryGetValue(documentId, out var list))
                notes.Add(documentId, list = []);
            list.Add(Text(data, "note"));
        }

        var documents = new List<PaperlessCoverageDocument>();
        var originals = new Dictionary<int, (string Path, string MediaType)>();
        foreach (var row in documentRows.Where(row => !IsDeleted(row)).OrderBy(Id))
        {
            var data = Fields(row);
            var id = Id(row);
            var path = Text(row, "__exported_file_name__");
            var mediaType = Text(data, "mime_type");
            if (string.IsNullOrWhiteSpace(mediaType) || !originals.TryAdd(id, (path, mediaType)))
                throw new InvalidDataException("An exported document has an invalid ID or media type.");
            var tags = data["tags"] as JsonArray
                ?? throw new InvalidDataException("An exported document has no tag list.");
            var document = new PaperlessDocument(id, Text(data, "title"), OptionalText(data, "created"),
                OptionalId(data, "correspondent"), OptionalId(data, "document_type"),
                tags.Select(item => PositiveId(item)).ToArray(), OptionalId(data, "owner"),
                values.GetValueOrDefault(id) ?? [], notes.GetValueOrDefault(id) ?? [],
                Text(data, "content"), OptionalId(data, "storage_path"));
            await using var original = OpenFile(root, path);
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(original, cancellationToken).ConfigureAwait(false));
            documents.Add(new PaperlessCoverageDocument(document, hash));
        }
        if (documents.Count == 0)
            throw new InvalidDataException("The export contains no documents or uses a split manifest.");
        if (values.Keys.Concat(notes.Keys).Any(id => !originals.ContainsKey(id)))
            throw new InvalidDataException("An exported relationship refers to a missing document.");

        return new PaperlessExportSource(root,
            new PaperlessCoverageSource(documents, Labels("correspondent"), Labels("documenttype"),
                Labels("tag", parent: true), Labels("storagepath"), fields), originals);
    }

    public PaperlessCoverageSource Export() => _export;

    public Task<PaperlessImportOriginal> OpenOriginalAsync(int sourceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_originals.TryGetValue(sourceId, out var original))
            throw new InvalidDataException("The exported original is missing.");
        return Task.FromResult(new PaperlessImportOriginal(original.MediaType, OpenFile(_root, original.Path)));
    }

    static FileStream OpenFile(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains('\\', StringComparison.Ordinal))
            throw new InvalidDataException("Invalid export path.");
        var parts = relative.Split('/');
        if (parts.Length == 0 || parts.Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Invalid export path.");
        var path = root;
        for (var index = 0; index < parts.Length; index++)
        {
            path = Path.Combine(path, parts[index]);
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0
                || ((attributes & FileAttributes.Directory) != 0) != (index < parts.Length - 1))
                throw new InvalidDataException("An export path is not a regular file.");
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    static void CheckDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("The export root must be a directory, not a link.");
    }

    static JsonObject Fields(JsonObject row) => row["fields"] as JsonObject
        ?? throw new InvalidDataException("An export record has no fields.");

    static bool IsDeleted(JsonObject row)
    {
        var value = Fields(row)["deleted_at"];
        if (value is null)
            return false;
        if (string.IsNullOrWhiteSpace(value.GetValue<string>()))
            throw new InvalidDataException("An export deletion timestamp is invalid.");
        return true;
    }

    static string Text(JsonObject row, string name) => row[name]?.GetValue<string>()
        ?? throw new InvalidDataException("An export field is missing.");

    static string? OptionalText(JsonObject row, string name) =>
        row.ContainsKey(name) ? row[name]?.GetValue<string>() : throw new InvalidDataException("An export field is missing.");

    static int Id(JsonObject row) => RequiredId(row, "pk");
    static int RequiredId(JsonObject row, string name) => PositiveId(row[name]);
    static int PositiveId(JsonNode? value) => value?.GetValue<int>() is > 0 and var id ? id
        : throw new InvalidDataException("An export ID is invalid.");
    static int? OptionalId(JsonObject row, string name) => row.ContainsKey(name)
        ? row[name] is { } value ? PositiveId(value) : null
        : throw new InvalidDataException("An export relationship is missing.");
}
