using System.Globalization;
using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Imaging;
using Kenny.Core.Ocr;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Jobs;

/// <summary>Backfills accepted jobs through the shared archive writer without changing their job folders.</summary>
public sealed class DoneJobBackfill(
    IDbContextFactory<KennyDb> databases,
    JobStore jobs,
    JobFolders folders,
    DocumentWriter writer,
    ArchiveContextProvider contexts)
{
    static readonly JsonSerializerOptions Json = new();

    /// <summary>Files every Done job once and reports only IDs, artifact names and missing field names.</summary>
    public async Task<DoneJobBackfillReport> BackfillAsync(CancellationToken cancellationToken)
    {
        var done = (await jobs.FindAsync(job => job.State == JobState.Done, cancellationToken).ConfigureAwait(false))
            .OrderBy(job => job.Created).ThenBy(job => job.Id).ToList();
        var entries = new List<DoneJobBackfillReport.Entry>(done.Count);
        foreach (var job in done)
            entries.Add(await BackfillAsync(job, cancellationToken).ConfigureAwait(false));
        return new DoneJobBackfillReport(entries);
    }

    async Task<DoneJobBackfillReport.Entry> BackfillAsync(Job job, CancellationToken cancellationToken)
    {
        var source = new DocumentDetails.SourceLink("scan", job.Id, 1);
        var lookup = await writer.LookupAsync(source, cancellationToken).ConfigureAwait(false);
        if (lookup.State == DocumentSourceState.Filed)
            return Entry(job.Id, DoneJobBackfillReport.FilingOutcome.AlreadyFiled, lookup.DocumentId, []);
        if (lookup.State == DocumentSourceState.PermanentlyDeleted)
            return Entry(job.Id, DoneJobBackfillReport.FilingOutcome.PermanentlyDeleted, null, []);

        var issues = new List<DoneJobBackfillReport.Issue>();
        var draft = await ReadDraftAsync(job.Id, issues, cancellationToken).ConfigureAwait(false);
        if (draft is null)
            return Entry(job.Id, DoneJobBackfillReport.FilingOutcome.Skipped, null, issues);
        if (string.IsNullOrWhiteSpace(job.ReviewedBy) || job.Reviewed is null)
            AddRequired(issues, "review-provenance-missing",
                string.IsNullOrWhiteSpace(job.ReviewedBy) ? "reviewed_by" : "reviewed");
        if (string.IsNullOrWhiteSpace(Text.Clean(draft.Title)))
            AddRequired(issues, "reviewed-title-missing", JobFolders.ReviewDraft);

        var ownerId = await FindOwnerAsync(job.User, cancellationToken).ConfigureAwait(false);
        if (ownerId is null)
            AddRequired(issues, "owner-account-missing", "owner");

        var captured = folders.Pages(job.Id);
        var capturedPages = folders.CapturedPages(job.Id);
        if (captured.Count == 0)
            AddRequired(issues, "originals-missing", "page-*");
        if (job.Pages > 0 && captured.Count != job.Pages)
            AddRequired(issues, "source-page-count-mismatch", JobFolders.PagesJson);
        var pages = capturedPages.Select((page, index) =>
            new PageInput(index + 1, page.Number, Path.GetFileName(captured[index]))).ToList();
        var sourcePages = pages.ToDictionary(page => page.SourceNumber);

        var texts = await ReadTextsAsync(job.Id, sourcePages, issues, cancellationToken).ConfigureAwait(false);
        var assets = new List<AssetInput>();
        for (var index = 0; index < captured.Count; index++)
            assets.Add(new(DocumentAssetKind.Original, MediaType(captured[index]), captured[index],
                [new(1, pages[index].Number)]));
        await AddDerivativesAsync(job.Id, pages, assets, issues, cancellationToken).ConfigureAwait(false);

        var metadata = await ResolveMetadataAsync(draft, issues, cancellationToken).ConfigureAwait(false);
        if (issues.Any(issue => issue.Severity == DoneJobBackfillReport.IssueSeverity.Required)
            || ownerId is null || metadata is null || string.IsNullOrWhiteSpace(job.ReviewedBy) || job.Reviewed is null)
            return Entry(job.Id, DoneJobBackfillReport.FilingOutcome.Skipped, null, issues);

        var streams = new List<FileStream>();
        try
        {
            var filingAssets = assets.Select(asset =>
            {
                var stream = new FileStream(asset.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                streams.Add(stream);
                return new DocumentFiling.Asset(asset.Kind, asset.MediaType, stream, asset.Pages);
            }).ToList();
            var filingPages = pages.Select(page =>
                new DocumentFiling.Page(page.Number, page.SourceNumber, texts[page.SourceNumber])).ToList();
            var filing = new DocumentFiling(source, ownerId.Value, draft.Title, filingPages, filingAssets)
            {
                ReviewedBy = job.ReviewedBy,
                ReviewedAt = job.Reviewed.Value,
                Summary = draft.Summary,
                DocumentDate = metadata.Date,
                CorrespondentId = metadata.CorrespondentId,
                TypeId = metadata.TypeId,
                TagIds = metadata.TagIds,
                Fields = metadata.Fields,
                JobIds = [job.Id],
            };
            var documentId = await writer.FileAsync(filing, cancellationToken).ConfigureAwait(false);
            return Entry(job.Id, DoneJobBackfillReport.FilingOutcome.Filed, documentId, issues);
        }
        finally
        {
            foreach (var stream in streams)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    async Task<int?> FindOwnerAsync(string username, CancellationToken cancellationToken)
    {
        var normalized = username.ToUpperInvariant();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Accounts.Where(account => account.NormalizedUsername == normalized)
            .Select(account => (int?)account.Id).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task<ReviewDraft?> ReadDraftAsync(string jobId, List<DoneJobBackfillReport.Issue> issues,
        CancellationToken cancellationToken)
    {
        if (!folders.Exists(jobId, JobFolders.ReviewDraft))
        {
            AddRequired(issues, "review-draft-missing", JobFolders.ReviewDraft);
            return null;
        }
        await using var stream = File.OpenRead(folders.File(jobId, JobFolders.ReviewDraft));
        try
        {
            var draft = await JsonSerializer.DeserializeAsync<ReviewDraft>(stream, Json, cancellationToken).ConfigureAwait(false);
            if (draft is not null)
                return draft;
            AddRequired(issues, "review-draft-invalid", JobFolders.ReviewDraft);
        }
        catch (JsonException)
        {
            AddRequired(issues, "review-draft-invalid", JobFolders.ReviewDraft);
        }
        return null;
    }

    async Task<IReadOnlyDictionary<int, List<DocumentDetails.PageText>>> ReadTextsAsync(
        string jobId,
        IReadOnlyDictionary<int, PageInput> pages,
        List<DoneJobBackfillReport.Issue> issues,
        CancellationToken cancellationToken)
    {
        var texts = pages.Keys.ToDictionary(page => page, _ => new List<DocumentDetails.PageText>());
        await AddEngineAsync(OcrEngine.Tesseract, PageTextEngine.Tesseract, JobFolders.TesseractPagesJson);
        await AddEngineAsync(OcrEngine.Mistral, PageTextEngine.Mistral, JobFolders.MistralPagesJson);
        return texts;

        async Task AddEngineAsync(OcrEngine engine, PageTextEngine archiveEngine, string name)
        {
            if (!folders.Exists(jobId, name))
            {
                AddMissing(issues, "ocr-pages-missing", $"{engine}:{name}");
                return;
            }
            List<OcrPage>? values;
            await using (var stream = File.OpenRead(folders.File(jobId, name)))
            {
                try
                {
                    values = await JsonSerializer.DeserializeAsync<List<OcrPage>>(stream, Json, cancellationToken).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    AddMissing(issues, "ocr-pages-invalid", $"{engine}:{name}");
                    return;
                }
            }
            if (values is null)
            {
                AddMissing(issues, "ocr-pages-invalid", $"{engine}:{name}");
                return;
            }
            var valid = new List<OcrPage>();
            foreach (var value in values)
            {
                if (!pages.ContainsKey(value.SourcePage))
                {
                    AddMissing(issues, "ocr-source-page-invalid", $"{engine}:{name}");
                    continue;
                }
                valid.Add(value);
            }
            if (valid.Select(value => value.SourcePage).Distinct().Count() != valid.Count)
            {
                AddMissing(issues, "ocr-source-page-duplicate", $"{engine}:{name}");
                return;
            }
            foreach (var value in valid)
                texts[value.SourcePage].Add(new(archiveEngine, value.Text));
        }
    }

    async Task AddDerivativesAsync(string jobId, IReadOnlyList<PageInput> pages, List<AssetInput> assets,
        List<DoneJobBackfillReport.Issue> issues, CancellationToken cancellationToken)
    {
        if (!folders.Exists(jobId, JobFolders.PagesJson))
        {
            AddMissing(issues, "page-manifest-missing", JobFolders.PagesJson);
            return;
        }
        List<EnhancedPage>? manifest;
        await using (var stream = File.OpenRead(folders.File(jobId, JobFolders.PagesJson)))
        {
            try
            {
                manifest = await JsonSerializer.DeserializeAsync<List<EnhancedPage>>(stream, Json, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                AddMissing(issues, "page-manifest-invalid", JobFolders.PagesJson);
                return;
            }
        }
        if (manifest is null)
        {
            AddMissing(issues, "page-manifest-invalid", JobFolders.PagesJson);
            return;
        }
        var bySource = manifest.GroupBy(page => page.Number).ToDictionary(group => group.Key, group => group.ToList());
        if (manifest.Count != pages.Count || bySource.Count != pages.Count || pages.Any(page => !bySource.ContainsKey(page.SourceNumber)))
        {
            AddRequired(issues, "page-manifest-mismatch", JobFolders.PagesJson);
            return;
        }

        var pdfMappings = new List<DocumentFiling.AssetPage>();
        foreach (var page in pages)
        {
            var enhanced = bySource[page.SourceNumber].Single();
            var expectedPreview = JobFolders.EnhancedPage(page.SourceNumber);
            if (!string.Equals(enhanced.OriginalFile, page.OriginalFile, StringComparison.Ordinal)
                || !string.Equals(enhanced.PreviewFile, expectedPreview, StringComparison.Ordinal))
            {
                AddRequired(issues, "page-manifest-mismatch", JobFolders.PagesJson);
                return;
            }
            if (folders.Exists(jobId, expectedPreview))
            {
                assets.Add(new(DocumentAssetKind.Preview, "image/jpeg", folders.File(jobId, expectedPreview),
                    [new(1, page.Number)]));
            }
            else
            {
                AddMissing(issues, "preview-missing", expectedPreview);
            }
            if (!enhanced.Blank && enhanced.OcrPage is { } position)
                pdfMappings.Add(new(position, page.Number));
        }
        if (pdfMappings.Select(mapping => mapping.Number).Distinct().Count() != pdfMappings.Count
            || pdfMappings.Any(mapping => mapping.Number < 1))
        {
            AddRequired(issues, "page-manifest-mismatch", JobFolders.PagesJson);
            return;
        }

        if (folders.Exists(jobId, JobFolders.DocumentPdf))
            assets.Add(new(DocumentAssetKind.ArchivePdf, "application/pdf", folders.File(jobId, JobFolders.DocumentPdf),
                pdfMappings.OrderBy(mapping => mapping.Number).ToList()));
        else
            AddMissing(issues, "archive-pdf-missing", JobFolders.DocumentPdf);
    }

    async Task<Metadata?> ResolveMetadataAsync(ReviewDraft draft, List<DoneJobBackfillReport.Issue> issues,
        CancellationToken cancellationToken)
    {
        DateOnly? date = null;
        if (draft.Date.Trim().Length > 0)
        {
            date = Dates.ParseIso(draft.Date.Trim());
            if (date is null)
                AddRequired(issues, "reviewed-date-invalid", "Date");
        }

        var correspondent = Text.Clean(draft.Correspondent);
        var type = Text.Clean(draft.DocumentType);
        var tags = draft.Tags.Select(Text.Clean).Where(tag => tag.Length > 0).ToList();
        if (tags.Distinct(StringComparer.Ordinal).Count() != tags.Count)
            AddMissing(issues, "reviewed-tag-duplicate", "Tags");
        tags = tags.Distinct(StringComparer.Ordinal).ToList();
        if (draft.Fields.Where(field => field.Value.Trim().Length > 0)
            .GroupBy(field => field.Name, StringComparer.Ordinal).Any(group => group.Count() > 1))
            AddRequired(issues, "reviewed-field-duplicate", "Fields");
        if (issues.Any(issue => issue.Severity == DoneJobBackfillReport.IssueSeverity.Required))
            return null;

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        int? correspondentId = null;
        if (correspondent.Length > 0)
        {
            var target = await db.Set<Correspondent>().SingleOrDefaultAsync(item => item.Name == correspondent, cancellationToken)
                .ConfigureAwait(false);
            if (target is null)
            {
                target = new Correspondent { Name = correspondent };
                db.Add(target);
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            correspondentId = target.Id;
        }

        int? typeId = null;
        if (type.Length > 0)
        {
            var target = await db.Set<DocumentType>().SingleOrDefaultAsync(item => item.Name == type, cancellationToken)
                .ConfigureAwait(false);
            if (target is null)
            {
                target = new DocumentType { Name = type };
                db.Add(target);
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            typeId = target.Id;
        }

        var existingTags = await db.Set<DocumentTag>().Where(tag => tags.Contains(tag.Name)).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var name in tags)
        {
            if (existingTags.Any(tag => string.Equals(tag.Name, name, StringComparison.Ordinal)))
                continue;
            var created = new DocumentTag { Name = name };
            db.Add(created);
            existingTags.Add(created);
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var requestedFields = draft.Fields.Where(field => field.Value.Trim().Length > 0).ToList();
        var names = requestedFields.Select(field => field.Name).ToList();
        var definitions = await db.Set<DocumentField>().Where(field => names.Contains(field.Name)).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var context = contexts.Get();
        foreach (var field in requestedFields)
        {
            var definition = definitions.SingleOrDefault(item => string.Equals(item.Name, field.Name, StringComparison.Ordinal));
            if (definition is null)
            {
                var kind = ReviewDrafts.FieldType(field.Name, context) switch
                {
                    "monetary" => DocumentFieldKind.Money,
                    "date" => DocumentFieldKind.Date,
                    "string" => DocumentFieldKind.Text,
                    _ => (DocumentFieldKind?)null,
                };
                if (kind is null || context?.HasCustomField(field.Name) != true)
                {
                    AddRequired(issues, "reviewed-field-definition-missing", field.Name);
                    continue;
                }
                definition = new DocumentField { Name = field.Name, Kind = kind.Value };
                db.Add(definition);
                definitions.Add(definition);
            }
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<DocumentFiling.Field>();
        foreach (var field in requestedFields)
        {
            var definition = definitions.SingleOrDefault(item => string.Equals(item.Name, field.Name, StringComparison.Ordinal));
            if (definition is null)
                continue;
            if (!TryMapField(definition, field.Value.Trim(), out var value))
            {
                AddRequired(issues, "reviewed-field-invalid", field.Name);
                continue;
            }
            values.Add(value);
        }
        if (issues.Any(issue => issue.Severity == DoneJobBackfillReport.IssueSeverity.Required))
            return null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(date, correspondentId, typeId, existingTags.Select(tag => tag.Id).ToList(), values);
    }

    static bool TryMapField(DocumentField definition, string value, out DocumentFiling.Field mapped)
    {
        mapped = default!;
        switch (definition.Kind)
        {
            case DocumentFieldKind.Text:
                mapped = new(definition.Id, Text: value);
                return true;
            case DocumentFieldKind.Date:
                var parsedDate = PaperlessValues.ForField("date", value);
                if (parsedDate.Problem is null && Dates.ParseIso(parsedDate.Value) is { } date)
                {
                    mapped = new(definition.Id, Date: date);
                    return true;
                }
                return false;
            case DocumentFieldKind.Money:
                var parsedMoney = PaperlessValues.ForField("monetary", value);
                if (parsedMoney.Problem is not null || parsedMoney.Value.Length <= 3
                    || !decimal.TryParse(parsedMoney.Value.AsSpan(3), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var amount))
                    return false;
                mapped = new(definition.Id, Number: amount, Currency: parsedMoney.Value[..3]);
                return true;
            case DocumentFieldKind.WholeNumber:
            case DocumentFieldKind.Number:
            case DocumentFieldKind.Boolean:
            default:
                return false;
        }
    }

    static string MediaType(string path) => Path.GetExtension(path) switch
    {
        ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    static DoneJobBackfillReport.Entry Entry(string jobId, DoneJobBackfillReport.FilingOutcome outcome, Guid? documentId,
        IReadOnlyList<DoneJobBackfillReport.Issue> issues) =>
        new(jobId, outcome, documentId, issues);

    static void AddRequired(List<DoneJobBackfillReport.Issue> issues, string code, string artifact) =>
        issues.Add(new(DoneJobBackfillReport.IssueSeverity.Required, code, artifact));

    static void AddMissing(List<DoneJobBackfillReport.Issue> issues, string code, string artifact) =>
        issues.Add(new(DoneJobBackfillReport.IssueSeverity.Missing, code, artifact));

    sealed record PageInput(int Number, int SourceNumber, string OriginalFile);
    sealed record AssetInput(DocumentAssetKind Kind, string MediaType, string Path,
        IReadOnlyList<DocumentFiling.AssetPage> Pages);
    sealed record Metadata(DateOnly? Date, int? CorrespondentId, int? TypeId, IReadOnlyList<int> TagIds,
        IReadOnlyList<DocumentFiling.Field> Fields);
}
