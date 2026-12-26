using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Kenny.Core.Paperless;

public sealed partial class PaperlessClient
{
    /// <summary>
    /// Checks REST inventory and reads against a complete independent export. Returns the number of verified
    /// documents only on success; a refusal or discrepancy never returns a partial count.
    /// </summary>
    public async Task<PaperlessResult<int?>> CheckCoverageAsync(PaperlessCoverageSource source, CancellationToken cancellationToken)
    {
        var expectedIds = source.Documents.Select(entry => entry.Document.Id).ToHashSet();
        if (expectedIds.Count != source.Documents.Count || expectedIds.Any(id => id <= 0))
            return ReadFailure<int?>("export document IDs", PaperlessProblem.InconsistentSource, status: 0);

        var inventory = await ReadPagesAsync("documents", "id",
            row => Id(row["id"]) is { } id ? new DocumentId(id) : null,
            row => row.Id, retry: true, cancellationToken).ConfigureAwait(false);
        if (!inventory.Succeeded)
            return inventory.As<int?>();
        if (inventory.Value is not { } visible)
            return ReadFailure<int?>("documents", PaperlessProblem.InvalidResponse);
        var visibleIds = visible.Select(row => row.Id).ToHashSet();
        if (!expectedIds.IsSubsetOf(visibleIds))
            return ReadFailure<int?>("documents", PaperlessProblem.IncompleteInventory);
        if (!visibleIds.SetEquals(expectedIds))
            return ReadFailure<int?>("documents", PaperlessProblem.InconsistentSource);

        foreach (var (kind, expected) in new (LabelKind, IReadOnlyList<PaperlessLabel>)[]
        {
            (LabelKind.Correspondent, source.Correspondents), (LabelKind.DocumentType, source.DocumentTypes),
            (LabelKind.Tag, source.Tags), (LabelKind.StoragePath, source.StoragePaths),
        })
        {
            var labels = await LabelsAsync(kind, retry: true, cancellationToken).ConfigureAwait(false);
            if (!labels.Succeeded)
                return labels.As<int?>();
            if (labels.Value is not { } actual)
                return ReadFailure<int?>(PathOf(kind), PaperlessProblem.InvalidResponse);
            if (CatalogProblem(expected, actual, label => label.Id) is { } problem)
                return ReadFailure<int?>(PathOf(kind), problem);
        }

        var fields = await CustomFieldsAsync(retry: true, cancellationToken).ConfigureAwait(false);
        if (!fields.Succeeded)
            return fields.As<int?>();
        if (fields.Value is not { } definitions)
            return ReadFailure<int?>("custom_fields", PaperlessProblem.InvalidResponse);
        if (CatalogProblem(source.CustomFields, definitions, field => field.Id) is { } fieldProblem)
            return ReadFailure<int?>("custom_fields", fieldProblem);

        var correspondents = source.Correspondents.Select(label => label.Id).ToHashSet();
        var types = source.DocumentTypes.Select(label => label.Id).ToHashSet();
        var tags = source.Tags.Select(label => label.Id).ToHashSet();
        var paths = source.StoragePaths.Select(label => label.Id).ToHashSet();
        var fieldTypes = definitions.ToDictionary(field => field.Id, field => field.DataType);
        if (source.Tags.Any(tag => !ContainsOptional(tags, tag.Parent) || tag.Parent == tag.Id))
            return ReadFailure<int?>("tag parents", PaperlessProblem.InconsistentSource);

        foreach (var entry in source.Documents.OrderBy(entry => entry.Document.Id))
        {
            var expected = entry.Document;
            var document = await DocumentAsync(expected.Id, withContent: true, cancellationToken).ConfigureAwait(false);
            if (!document.Succeeded)
                return document.As<int?>();
            if (document.Value is not { } actual)
                return ReadFailure<int?>($"documents/{expected.Id}", PaperlessProblem.InvalidResponse);
            if (!string.Equals(actual.Content, expected.Content, StringComparison.Ordinal))
                return ReadFailure<int?>($"documents/{expected.Id}/content", PaperlessProblem.InconsistentSource);
            if (actual.Title != expected.Title || actual.Created != expected.Created
                || !actual.Notes.Order(StringComparer.Ordinal).SequenceEqual(expected.Notes.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                return ReadFailure<int?>($"documents/{expected.Id}/metadata", PaperlessProblem.InconsistentSource);
            if (actual.Owner != expected.Owner
                || actual.Correspondent != expected.Correspondent || !ContainsOptional(correspondents, actual.Correspondent)
                || actual.DocumentType != expected.DocumentType || !ContainsOptional(types, actual.DocumentType)
                || actual.StoragePath != expected.StoragePath || !ContainsOptional(paths, actual.StoragePath)
                || !tags.IsSupersetOf(actual.Tags) || !TagsMatch(actual.Tags, expected.Tags)
                || !FieldsMatch(expected.CustomFields, actual.CustomFields, fieldTypes, expectedIds))
                return ReadFailure<int?>($"documents/{expected.Id}/relationships", PaperlessProblem.InconsistentSource);

            var original = await SendAsync(() => Get($"api/documents/{expected.Id}/download/?original=true"), HashOriginalAsync,
                timings.RequestTimeout, retry: true, cancellationToken).ConfigureAwait(false);
            if (!original.Succeeded)
                return original.As<int?>();
            if (!string.Equals(original.Value, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                return ReadFailure<int?>($"documents/{expected.Id}/original", PaperlessProblem.InconsistentSource);
        }
        return PaperlessResult.Ok<int?>(visible.Count);
    }

    static bool ContainsOptional(HashSet<int> ids, int? id) => id is null || ids.Contains(id.Value);

    static bool TagsMatch(IReadOnlyList<int> actual, IReadOnlyList<int> expected) =>
        actual.Count == expected.Count && actual.ToHashSet().SetEquals(expected);

    static PaperlessProblem? CatalogProblem<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual, Func<T, int> idOf)
    {
        var expectedIds = expected.Select(idOf).ToHashSet();
        if (expectedIds.Count != expected.Count)
            return PaperlessProblem.InconsistentSource;
        if (!expectedIds.IsSubsetOf(actual.Select(idOf)))
            return PaperlessProblem.IncompleteInventory;
        return expected.ToHashSet().SetEquals(actual) ? null : PaperlessProblem.InconsistentSource;
    }

    static bool FieldsMatch(IReadOnlyList<PaperlessFieldValue> expected, IReadOnlyList<PaperlessFieldValue> actual,
        Dictionary<int, string> fieldTypes, HashSet<int> documentIds)
    {
        if (expected.Count != actual.Count)
            return false;
        var byId = actual.ToDictionary(field => field.Field);
        var used = new HashSet<int>();
        foreach (var field in expected)
        {
            if (!used.Add(field.Field) || !fieldTypes.TryGetValue(field.Field, out var type)
                || !byId.TryGetValue(field.Field, out var seen) || !JsonNode.DeepEquals(field.Value, seen.Value))
                return false;
            if (type == "documentlink" && seen.Value is not null
                && (seen.Value is not JsonArray links || links.Any(link => Id(link) is not { } id || !documentIds.Contains(id))))
                return false;
        }
        return true;
    }

    static async Task<string?> HashOriginalAsync(HttpContent content, CancellationToken cancellationToken)
    {
        using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    sealed record DocumentId(int Id);
}
