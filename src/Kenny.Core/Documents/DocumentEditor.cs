using System.Data;
using System.Globalization;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Jobs;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kenny.Core.Documents;

/// <summary>Opens and corrects archive metadata without using source jobs or mutating archived bytes.</summary>
public sealed class DocumentEditor(
    IDbContextFactory<KennyDb> databases,
    DocumentReader reader,
    TimeProvider time)
{
    /// <summary>Checks access, revision and validation without mutating the document or its vocabulary.</summary>
    public async Task<DocumentCorrectionResult> CheckAsync(
        Guid id, DocumentCorrectionDraft draft, SignedInUser? caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(draft.Metadata);
        if (caller is null)
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.NotFound);

        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var revision = await DocumentReader.VisibleTo(db, caller).Where(d => d.Id == id)
            .Select(d => (int?)d.Revision).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (revision is null)
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.NotFound);
        if (revision.Value != draft.Revision)
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.Conflict);
        var definitions = await db.Set<DocumentField>().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var validation = ValidateAndParse(draft.Metadata, definitions);
        return validation.Problems.Count > 0
            ? new(DocumentCorrectionStatus.Invalid, validation.Problems)
            : DocumentCorrectionResult.Problem(DocumentCorrectionStatus.Unchanged);
    }

    /// <summary>Returns an archive document, its correction history and vocabulary only when it is visible to the caller.</summary>
    public async Task<DocumentEditorSnapshot?> GetAsync(Guid id, SignedInUser? caller, CancellationToken cancellationToken)
    {
        var document = await reader.GetAsync(id, caller, cancellationToken).ConfigureAwait(false);
        if (document is null)
            return null;
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var correspondents = await db.Set<Correspondent>().AsNoTracking().OrderBy(v => v.Name)
            .Select(v => new DocumentDetails.Label(v.Id, v.Name)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var types = await db.Set<DocumentType>().AsNoTracking().OrderBy(v => v.Name)
            .Select(v => new DocumentDetails.Label(v.Id, v.Name)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var tags = await db.Set<DocumentTag>().AsNoTracking().OrderBy(v => v.Name)
            .Select(v => new DocumentDetails.Label(v.Id, v.Name)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var fields = await db.Set<DocumentField>().AsNoTracking().OrderBy(v => v.Name)
            .Select(v => new DocumentEditorSnapshot.Field(v.Id, v.Name, v.Kind)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new(document, correspondents, types, tags, fields);
    }

    /// <summary>
    /// Confirms a metadata-only correction at the loaded revision. Access is checked again in the write transaction.
    /// </summary>
    public async Task<DocumentCorrectionResult> CorrectAsync(
        Guid id, DocumentCorrectionDraft draft, SignedInUser? caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(draft.Metadata);
        if (caller is null)
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.NotFound);

        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        var document = await DocumentReader.VisibleTo(db, caller)
            .Include(d => d.Correspondent).Include(d => d.Type).Include(d => d.Tags)
            .Include(d => d.Fields).ThenInclude(f => f.Field)
            .SingleOrDefaultAsync(d => d.Id == id, cancellationToken).ConfigureAwait(false);
        if (document is null)
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.NotFound);
        if (document.Revision != draft.Revision)
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.Conflict);

        var definitions = await db.Set<DocumentField>().ToListAsync(cancellationToken).ConfigureAwait(false);
        var validation = ValidateAndParse(draft.Metadata, definitions);
        if (validation.Problems.Count > 0)
            return new(DocumentCorrectionStatus.Invalid, validation.Problems);

        var before = Snapshot(document);
        document.Title = Text.Clean(draft.Metadata.Title);
        document.Summary = draft.Metadata.Summary.Trim();
        document.DocumentDate = validation.Date;
        document.Correspondent = await ResolveAsync(db.Set<Correspondent>(), draft.Metadata.Correspondent,
            name => new Correspondent { Name = name }, cancellationToken).ConfigureAwait(false);
        document.Type = await ResolveAsync(db.Set<DocumentType>(), draft.Metadata.DocumentType,
            name => new DocumentType { Name = name }, cancellationToken).ConfigureAwait(false);

        var tagNames = draft.Metadata.Tags.Select(Text.Clean).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var tags = tagNames.Length == 0 ? [] : await db.Set<DocumentTag>().Where(t => tagNames.Contains(t.Name))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var missing in tagNames.Except(tags.Select(t => t.Name), StringComparer.Ordinal))
        {
            var tag = new DocumentTag { Name = missing };
            db.Add(tag);
            tags.Add(tag);
        }
        document.Tags.Clear();
        foreach (var tag in tags)
            document.Tags.Add(tag);

        var currentFields = document.Fields.ToDictionary(f => f.FieldId);
        foreach (var old in currentFields.Values.Where(f => validation.Fields.All(v => v.Definition.Id != f.FieldId)).ToArray())
        {
            document.Fields.Remove(old);
            db.Remove(old);
        }
        foreach (var value in validation.Fields)
        {
            if (!currentFields.TryGetValue(value.Definition.Id, out var field))
            {
                field = new DocumentFieldValue
                {
                    Field = value.Definition,
                    Kind = value.Definition.Kind,
                };
                document.Fields.Add(field);
            }
            field.Text = value.Text;
            field.Date = value.Date;
            field.WholeNumber = value.WholeNumber;
            field.Number = value.Number;
            field.Boolean = value.Boolean;
            field.Currency = value.Currency;
        }

        var after = Snapshot(document);
        if (string.Equals(before.ToJson(), after.ToJson(), StringComparison.Ordinal))
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.Unchanged);

        document.Revision++;
        var correction = new DocumentCorrection
        {
            Revision = document.Revision,
            ReviewedById = caller.Id,
            ReviewedBy = caller.DisplayName,
            ReviewedAt = time.GetUtcNow(),
            BeforeJson = before.ToJson(),
            AfterJson = after.ToJson(),
        };
        db.Add(correction);
        document.Corrections.Add(correction);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.Saved);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
        {
            return DocumentCorrectionResult.Problem(DocumentCorrectionStatus.Conflict);
        }
    }

    /// <summary>Builds the editable draft from a detached archive read.</summary>
    public static DocumentCorrectionDraft Draft(DocumentDetails document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var draft = new DocumentCorrectionDraft { Revision = document.Revision };
        draft.Metadata.Title = document.Title;
        draft.Metadata.Summary = document.Summary;
        draft.Metadata.Date = document.DocumentDate is { } date ? Dates.ToIso(date) : "";
        draft.Metadata.Correspondent = document.Correspondent?.Name ?? "";
        draft.Metadata.DocumentType = document.Type?.Name ?? "";
        draft.Metadata.Tags.AddRange(document.Tags.Select(t => t.Name));
        foreach (var field in document.Fields)
            draft.Metadata.Fields.Add(new DraftField { Name = field.Name, Value = Display(field) });
        return draft;
    }

    /// <summary>The expected input shape for one custom field.</summary>
    public static string FieldHint(DocumentEditorSnapshot.Field field) => field.Kind switch
    {
        DocumentFieldKind.Money => "123,45 EUR",
        DocumentFieldKind.Date => "YYYY-MM-DD",
        DocumentFieldKind.WholeNumber => "123",
        DocumentFieldKind.Number => "123.45",
        DocumentFieldKind.Boolean => "true or false",
        _ => "",
    };

    internal static bool Matches(DocumentCorrectionDraft draft, DocumentDetails document)
    {
        var current = Draft(document).Metadata;
        return string.Equals(draft.Metadata.Title, current.Title, StringComparison.Ordinal)
            && string.Equals(draft.Metadata.Summary, current.Summary, StringComparison.Ordinal)
            && string.Equals(draft.Metadata.Date, current.Date, StringComparison.Ordinal)
            && string.Equals(draft.Metadata.Correspondent, current.Correspondent, StringComparison.Ordinal)
            && string.Equals(draft.Metadata.DocumentType, current.DocumentType, StringComparison.Ordinal)
            && draft.Metadata.Tags.Order(StringComparer.Ordinal).SequenceEqual(
                current.Tags.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            && draft.Metadata.Fields.OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => (f.Name, f.Value))
                .SequenceEqual(current.Fields.OrderBy(f => f.Name, StringComparer.Ordinal)
                    .Select(f => (f.Name, f.Value)));
    }

    static async Task<T?> ResolveAsync<T>(DbSet<T> set, string input, Func<string, T> create,
        CancellationToken cancellationToken) where T : class
    {
        var name = Text.Clean(input);
        if (name.Length == 0)
            return null;
        var found = await set.SingleOrDefaultAsync(
            v => EF.Property<string>(v, "Name") == name, cancellationToken).ConfigureAwait(false);
        if (found is not null)
            return found;
        found = create(name);
        set.Add(found);
        return found;
    }

    static Parsed ValidateAndParse(ReviewDraft draft, IReadOnlyList<DocumentField> definitions)
    {
        var problems = new List<DocumentEditProblem>();
        var title = Text.Clean(draft.Title);
        if (title.Length == 0)
            problems.Add(new(DocumentCorrectionProblem.TitleMissing, "title"));
        else if (Text.Length(title) > PaperlessValues.MaxTextLength)
            problems.Add(new(DocumentCorrectionProblem.TitleTooLong, "title"));
        var dateText = draft.Date.Trim();
        var date = dateText.Length == 0 ? null : Dates.ParseIso(dateText);
        if (dateText.Length > 0 && date is null)
            problems.Add(new(DocumentCorrectionProblem.DateInvalid, "date"));

        foreach (var value in new[] { ("correspondent", draft.Correspondent), ("type", draft.DocumentType) }
                     .Concat(draft.Tags.Select((tag, i) => ($"tag-{i}", tag))))
        {
            if (Text.Length(Text.Clean(value.Item2)) > PaperlessValues.MaxTextLength)
                problems.Add(new(DocumentCorrectionProblem.LabelTooLong, value.Item1));
        }

        var byName = definitions.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var fields = new List<ParsedField>();
        foreach (var input in draft.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Value)))
        {
            if (!byName.TryGetValue(input.Name, out var definition))
            {
                problems.Add(new(DocumentCorrectionProblem.FieldInvalid, "field-" + input.Name, "unknown field"));
                continue;
            }
            var text = input.Value.Trim();
            ParsedField? parsed = definition.Kind switch
            {
                DocumentFieldKind.Text when Text.Length(text) <= PaperlessValues.MaxTextLength =>
                    new(definition, Text: text),
                DocumentFieldKind.Date when Dates.ParseIso(text) is { } parsedDate =>
                    new(definition, Date: parsedDate),
                DocumentFieldKind.WholeNumber when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole) =>
                    new(definition, WholeNumber: whole),
                DocumentFieldKind.Number when decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) =>
                    new(definition, Number: number),
                DocumentFieldKind.Boolean when bool.TryParse(text, out var boolean) =>
                    new(definition, Boolean: boolean),
                DocumentFieldKind.Money when PaperlessValues.Amount(text) is { } amount &&
                    decimal.TryParse(amount[3..], NumberStyles.Number, CultureInfo.InvariantCulture, out var money) =>
                    new(definition, Number: money, Currency: amount[..3]),
                _ => null,
            };
            if (parsed is null)
                problems.Add(new(DocumentCorrectionProblem.FieldInvalid, "field-" + input.Name));
            else
                fields.Add(parsed);
        }
        return new(problems, date, fields);
    }

    static DocumentMetadataSnapshot Snapshot(Document document) =>
        new(
            document.Title,
            document.Summary,
            document.DocumentDate,
            document.Correspondent?.Name,
            document.Type?.Name,
            document.Tags.Select(t => t.Name).Order(StringComparer.Ordinal).ToArray(),
            document.Fields.OrderBy(f => f.Field.Name).ThenBy(f => f.FieldId)
                .Select(f => new DocumentMetadataSnapshot.Field(f.FieldId, f.Field.Name, f.Kind, Display(f))).ToArray());

    static string Display(DocumentDetails.Field field)
    {
        if (field.Text is { } text)
            return text;
        if (field.Date is { } date)
            return Dates.ToIso(date);
        if (field.WholeNumber is { } whole)
            return whole.ToString(CultureInfo.InvariantCulture);
        if (field.Number is { } number)
            return field.Kind == DocumentFieldKind.Money && field.Currency is { } currency
                ? currency + number.ToString("0.############################", CultureInfo.InvariantCulture)
                : number.ToString("0.############################", CultureInfo.InvariantCulture);
        if (field.Boolean is { } boolean)
            return boolean ? "true" : "false";
        return "";
    }

    static string Display(DocumentFieldValue field)
    {
        if (field.Text is { } text)
            return text;
        if (field.Date is { } date)
            return Dates.ToIso(date);
        if (field.WholeNumber is { } whole)
            return whole.ToString(CultureInfo.InvariantCulture);
        if (field.Number is { } number)
            return field.Kind == DocumentFieldKind.Money && field.Currency is { } currency
                ? currency + number.ToString("0.############################", CultureInfo.InvariantCulture)
                : number.ToString("0.############################", CultureInfo.InvariantCulture);
        if (field.Boolean is { } boolean)
            return boolean ? "true" : "false";
        return "";
    }

    sealed record Parsed(
        IReadOnlyList<DocumentEditProblem> Problems,
        DateOnly? Date,
        IReadOnlyList<ParsedField> Fields);

    sealed record ParsedField(
        DocumentField Definition,
        string? Text = null,
        DateOnly? Date = null,
        long? WholeNumber = null,
        decimal? Number = null,
        bool? Boolean = null,
        string? Currency = null);
}
