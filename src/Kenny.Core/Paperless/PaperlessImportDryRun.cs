using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core.Documents;
using static Kenny.Core.Paperless.PaperlessImportReport;

namespace Kenny.Core.Paperless;

/// <summary>Maps an independent P1 export entirely in memory, without validating REST access or filing documents.</summary>
public static class PaperlessImportDryRun
{
    /// <summary>Projects one part per Paperless document. Use a stable, distinct source namespace for each archive.</summary>
    public static PaperlessImportPlan Map(PaperlessCoverageSource source, string sourceNamespace)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceNamespace);
        if (sourceNamespace.EnumerateRunes().Count() > 128 || sourceNamespace.Contains('\0'))
            throw new ArgumentException("Invalid archive source namespace.", nameof(sourceNamespace));

        var issues = new HashSet<Issue>();
        var inventory = new List<InventoryCount>();
        var vocabulary = new List<PaperlessImportPlan.VocabularyEntry>();
        var relationshipReferences = 0;
        var documents = Index(source.Documents, item => item.Document.Id, SourceKind.Document);
        var correspondents = MapLabels(source.Correspondents, SourceKind.Correspondent);
        var types = MapLabels(source.DocumentTypes, SourceKind.DocumentType);
        var tags = MapLabels(source.Tags, SourceKind.Tag);
        var paths = MapLabels(source.StoragePaths, SourceKind.StoragePath);
        var fields = Index(source.CustomFields, field => field.Id, SourceKind.CustomField);
        var fieldKinds = new Dictionary<int, DocumentFieldKind>();
        foreach (var field in fields.Values)
        {
            if (FieldKind(field.DataType) is { } kind)
            {
                fieldKinds.Add(field.Id, kind);
                vocabulary.Add(new(SourceKind.CustomField, field.Id, field.Name, kind));
            }
            else
                issues.Add(new(IssueKind.Unsupported, SourceKind.CustomField, field.Id, "data_type", "no-target-type"));
        }
        inventory.Add(new(SourceKind.CustomField, source.CustomFields.Count, fieldKinds.Count));

        foreach (var tag in tags.Values.Where(tag => tag.Parent.HasValue))
        {
            relationshipReferences++;
            issues.Add(new(IssueKind.Unsupported, SourceKind.Tag, tag.Id, "parent", "flat-target-tags", tag.Parent));
            if (tag.Parent == tag.Id)
                issues.Add(new(IssueKind.Discrepancy, SourceKind.Tag, tag.Id, "parent", "self-reference", tag.Parent));
            else if (!Resolves(tags, tag.Parent))
                issues.Add(new(IssueKind.UnresolvedLink, SourceKind.Tag, tag.Id, "parent", "missing-or-ambiguous-target", tag.Parent));
        }

        foreach (var group in vocabulary.GroupBy(entry => (entry.Kind, entry.Name)))
        {
            var collision = group.Count() > 1;
            foreach (var entry in group)
            {
                if (collision)
                    issues.Add(new(IssueKind.Discrepancy, entry.Kind, entry.Id, "name", "target-name-collision"));
                if (!FitsName(entry.Name))
                    issues.Add(new(IssueKind.Discrepancy, entry.Kind, entry.Id, "name", "invalid-target-name"));
            }
        }

        var mapped = documents.ToDictionary(pair => pair.Key, pair => MapDocument(pair.Value));
        inventory.Add(new(SourceKind.Document, source.Documents.Count, mapped.Count));
        var originals = mapped.Where(pair => pair.Value.OriginalSha256 is not null)
            .GroupBy(pair => pair.Value.OriginalSha256, pair => pair.Key).ToArray();
        var duplicates = originals.Where(group => group.Count() > 1)
            .Select(group => group.Order().ToArray()).OrderBy(ids => ids[0]).ToArray();
        var report = new PaperlessImportReport(
            inventory.OrderBy(count => count.Kind).ToArray(), originals.Sum(group => group.Count()), originals.Length,
            mapped.Values.Sum(entry => entry.Tags.Count), mapped.Values.Sum(entry => entry.Fields.Count), duplicates,
            issues.OrderBy(issue => issue.Source).ThenBy(issue => issue.Id).ThenBy(issue => issue.Kind)
                .ThenBy(issue => issue.Field, StringComparer.Ordinal).ThenBy(issue => issue.Reason, StringComparer.Ordinal)
                .ThenBy(issue => issue.FieldId).ThenBy(issue => issue.RelatedId).ToArray())
        {
            ExpectedRelationshipReferences = relationshipReferences,
        };
        return new(vocabulary.ToArray(), mapped.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray(), report);

        SortedDictionary<int, T> Index<T>(IReadOnlyList<T> rows, Func<T, int> getId, SourceKind kind)
        {
            var index = new SortedDictionary<int, T>();
            foreach (var group in rows.GroupBy(getId))
            {
                if (group.Key <= 0)
                    issues.Add(new(IssueKind.Discrepancy, kind, group.Key, "id", "invalid-source-id"));
                if (group.Count() > 1)
                    issues.Add(new(IssueKind.Discrepancy, kind, group.Key, "id", "duplicate-source-id"));
                if (group.Key > 0 && group.Count() == 1)
                    index.Add(group.Key, group.Single());
            }
            return index;
        }

        SortedDictionary<int, PaperlessLabel> MapLabels(IReadOnlyList<PaperlessLabel> rows, SourceKind kind)
        {
            var index = Index(rows, label => label.Id, kind);
            if (kind != SourceKind.StoragePath)
                vocabulary.AddRange(index.Values.Select(label => new PaperlessImportPlan.VocabularyEntry(kind, label.Id, label.Name)));
            inventory.Add(new(kind, rows.Count, kind == SourceKind.StoragePath ? 0 : index.Count));
            return index;
        }

        PaperlessImportPlan.DocumentEntry MapDocument(PaperlessCoverageDocument entry)
        {
            var doc = entry.Document;
            void Add(IssueKind kind, string field, string reason, int? related = null, int? fieldId = null) =>
                issues.Add(new(kind, SourceKind.Document, doc.Id, field, reason, related, fieldId));
            int? MapLink<T>(SortedDictionary<int, T> targets, int? id, string field, int? fieldId = null)
            {
                if (id.HasValue)
                    relationshipReferences++;
                if (Resolves(targets, id))
                    return id;
                Add(IssueKind.UnresolvedLink, field, "missing-or-ambiguous-target", id, fieldId);
                return null;
            }

            var date = IsoDate(doc.Created);
            if (doc.Created is not null && date is null)
                Add(IssueKind.Discrepancy, "created", "invalid-date");
            if (!FitsName(doc.Title))
                Add(IssueKind.Discrepancy, "title", "invalid-target-title");
            var hash = entry.OriginalSha256 is { Length: 64 } candidate && candidate.All(char.IsAsciiHexDigit)
                ? candidate.ToLowerInvariant() : null;
            if (hash is null)
                Add(IssueKind.Discrepancy, "original", "invalid-sha256");
            Add(IssueKind.Unsupported, "owner", "requires-kenny-account", doc.Owner);
            if (doc.Content is null)
                Add(IssueKind.Discrepancy, "content", "missing-full-text");
            else
                Add(IssueKind.Unsupported, "content", "no-page-text-provenance");
            if (doc.StoragePath is not null)
            {
                Add(IssueKind.Unsupported, "storage_path", "no-target-field", doc.StoragePath);
                MapLink(paths, doc.StoragePath, "storage_path");
            }

            var assignedTags = new List<int>();
            foreach (var group in doc.Tags.GroupBy(id => id).OrderBy(group => group.Key))
            {
                if (group.Count() > 1)
                    Add(IssueKind.Discrepancy, "tags", "duplicate-assignment", group.Key);
                if (MapLink(tags, group.Key, "tags") is { } id)
                    assignedTags.Add(id);
            }

            var values = new List<DocumentDetails.Field>();
            var documentLinks = new List<int>();
            foreach (var group in doc.CustomFields.GroupBy(field => field.Field).OrderBy(group => group.Key))
            {
                if (group.Count() > 1)
                    Add(IssueKind.Discrepancy, "custom_fields", "duplicate-assignment", group.Key);
                if (MapLink(fields, group.Key, "custom_fields") is null)
                    continue;
                var definition = fields[group.Key];
                if (definition.DataType == "documentlink")
                {
                    foreach (var field in group.Where(field => field.Value is not null))
                    {
                        if (field.Value is not JsonArray links)
                        {
                            Add(IssueKind.Discrepancy, "documentlink", "invalid-value", fieldId: group.Key);
                            continue;
                        }
                        foreach (var link in links)
                        {
                            if (LinkId(link) is { } target)
                            {
                                if (MapLink(documents, target, "documentlink", group.Key) is { } linked)
                                    documentLinks.Add(linked);
                            }
                            else
                                Add(IssueKind.Discrepancy, "documentlink", "invalid-value", fieldId: group.Key);
                        }
                    }
                }
                if (group.Count() != 1 || group.Single().Value is not { } value)
                    continue;
                if (!fieldKinds.TryGetValue(group.Key, out var kind))
                    Add(IssueKind.Unsupported, "custom_fields", "no-target-type", group.Key);
                else if (MapValue(definition, kind, value) is { } mappedValue)
                    values.Add(mappedValue);
                else
                    Add(IssueKind.Discrepancy, "custom_fields", "invalid-value", group.Key);
            }

            var sourceDocument = doc with
            {
                Tags = doc.Tags.ToArray(),
                CustomFields = doc.CustomFields.Select(field => field with { Value = field.Value?.DeepClone() }).ToArray(),
                Notes = doc.Notes.ToArray(),
            };
            return new(new(sourceNamespace, doc.Id.ToString(CultureInfo.InvariantCulture), 1), doc.Title, date, hash,
                MapLink(correspondents, doc.Correspondent, "correspondent"), MapLink(types, doc.DocumentType, "document_type"),
                assignedTags.ToArray(), values.ToArray(), documentLinks.Distinct().Order().ToArray(), sourceDocument);
        }
    }

    static bool FitsName(string value) => !string.IsNullOrWhiteSpace(value)
        && value.EnumerateRunes().Count() <= 128 && !value.Contains('\0');

    static bool Resolves<T>(SortedDictionary<int, T> targets, int? id) => id is null || targets.ContainsKey(id.Value);

    static DateOnly? IsoDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    static DocumentFieldKind? FieldKind(string type) => type switch
    {
        "string" or "longtext" or "url" => DocumentFieldKind.Text,
        "date" => DocumentFieldKind.Date,
        "integer" => DocumentFieldKind.WholeNumber,
        "float" => DocumentFieldKind.Number,
        "boolean" => DocumentFieldKind.Boolean,
        "monetary" => DocumentFieldKind.Money,
        _ => null,
    };

    static DocumentDetails.Field? MapValue(PaperlessCustomField field, DocumentFieldKind kind, JsonNode value)
    {
        var json = JsonSerializer.SerializeToElement(value);
        var text = json.ValueKind == JsonValueKind.String ? json.GetString() : null;
        return kind switch
        {
            DocumentFieldKind.Text when text is not null && !text.Contains('\0') => Make(text: text),
            DocumentFieldKind.Date when IsoDate(text) is { } date => Make(date: date),
            DocumentFieldKind.WholeNumber when json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out var integer) =>
                Make(whole: integer),
            DocumentFieldKind.Number when json.ValueKind == JsonValueKind.Number && json.TryGetDecimal(out var number) =>
                Make(number: number),
            DocumentFieldKind.Boolean when json.ValueKind is JsonValueKind.True or JsonValueKind.False =>
                Make(boolean: json.GetBoolean()),
            DocumentFieldKind.Money when text is { Length: > 3 } && text.Take(3).All(char.IsAsciiLetterUpper)
                && decimal.TryParse(text.AsSpan(3), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var amount) => Make(number: amount, currency: text[..3]),
            _ => null,
        };

        DocumentDetails.Field Make(string? text = null, DateOnly? date = null, long? whole = null,
            decimal? number = null, bool? boolean = null, string? currency = null) =>
            new(field.Id, field.Name, kind, text, date, whole, number, boolean, currency);
    }

    static int? LinkId(JsonNode? value) => value?.GetValueKind() switch
    {
        JsonValueKind.Number when value.AsValue().TryGetValue<int>(out var id) && id > 0 => id,
        JsonValueKind.String when int.TryParse((string?)value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 => id,
        _ => null,
    };
}
