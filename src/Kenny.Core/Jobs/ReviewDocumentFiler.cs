using System.Globalization;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Ocr;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Jobs;

/// <summary>Builds the validated review filing from a job and commits it through <see cref="DocumentWriter"/>.</summary>
public sealed class ReviewDocumentFiler(
    IDbContextFactory<KennyDb> databases,
    JobProcessor processor,
    JobFolders folders,
    ArchiveContextProvider contexts,
    DocumentWriter writer)
{
    /// <summary>Files the current draft, or recovers the first committed filing for the job's source key.</summary>
    public async Task<FiledReview> FileAsync(
        Job job,
        ReviewDraft draft,
        string reviewer,
        DateTimeOffset reviewedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(reviewer);
        var source = new DocumentDetails.SourceLink("scan", job.Id, 1);
        var lookup = await writer.LookupAsync(source, cancellationToken).ConfigureAwait(false);
        // A Filed lookup always carries the document's ID.
        if (lookup.State == DocumentSourceState.Filed)
            return await ReadExistingAsync(lookup.DocumentId!.Value, cancellationToken).ConfigureAwait(false);
        if (lookup.State == DocumentSourceState.PermanentlyDeleted)
            throw new DocumentSourcePermanentlyDeletedException();

        var pages = await processor.PagesAsync(job.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException($"Job {job.Id} has no source page manifest.");
        if (pages.Count == 0)
            throw new IOException($"Job {job.Id} has no source pages.");
        var sourceFiles = folders.Pages(job.Id).ToDictionary(
            path => Path.GetFileName(path) ?? throw new IOException($"A source file for job {job.Id} has no name."),
            StringComparer.Ordinal);
        if (job.Source == JobSource.Pdf && folders.Exists(job.Id, JobFolders.OriginalPdf))
            sourceFiles.Add(JobFolders.OriginalPdf, folders.File(job.Id, JobFolders.OriginalPdf));
        var tesseract = await processor.OcrPagesAsync(job.Id, OcrEngine.Tesseract, cancellationToken).ConfigureAwait(false) ?? [];
        var mistral = await processor.OcrPagesAsync(job.Id, OcrEngine.Mistral, cancellationToken).ConfigureAwait(false) ?? [];
        var embedded = await processor.OcrPagesAsync(job.Id, PageTextEngine.Embedded, cancellationToken).ConfigureAwait(false) ?? [];
        var vocabulary = await ResolveVocabularyAsync(job, draft, cancellationToken).ConfigureAwait(false);
        var proposal = await processor.ProposalAsync(job.Id, cancellationToken).ConfigureAwait(false);
        // A tag the reviewer never saw, from a run that ended later, says nothing about its rule.
        var offered = draft.OfferedTags?.Concat(draft.Tags).ToHashSet(StringComparer.Ordinal);
        var evidence = proposal?.Review?.Checks
            .Where(check => check.Target.Kind != TargetKind.Tag || offered is null || offered.Contains(check.Value))
            .Select(check => new DocumentFiling.Evidence(
            check.Target.Kind, check.Target.Name, check.Value, check.Quote, check.Evidence, check.Grade, check.Reason)).ToList()
            ?? [];

        var filingPages = pages.Select(page =>
        {
            var texts = new List<DocumentDetails.PageText>();
            if (tesseract.FirstOrDefault(p => p.SourcePage == page.Number) is { } local)
                texts.Add(new(PageTextEngine.Tesseract, local.Text));
            if (mistral.FirstOrDefault(p => p.SourcePage == page.Number) is { } cloud)
                texts.Add(new(PageTextEngine.Mistral, cloud.Text));
            if (embedded.FirstOrDefault(p => p.SourcePage == page.Number) is { } layer)
                texts.Add(new(PageTextEngine.Embedded, layer.Text));
            return new DocumentFiling.Page(page.Number, page.Number, texts);
        }).ToList();

        var streams = new List<Stream>();
        try
        {
            var assets = new List<DocumentFiling.Asset>();
            foreach (var sourcePages in pages.GroupBy(page => page.OriginalFile, StringComparer.Ordinal))
            {
                if (!sourceFiles.TryGetValue(sourcePages.Key, out var original))
                    throw new IOException($"The source page {sourcePages.First().Number} for job {job.Id} is missing.");
                assets.Add(OpenAsset(original, DocumentAssetKind.Original,
                    sourcePages.Select(page => new DocumentFiling.AssetPage(
                        sourcePages.Key == JobFolders.OriginalPdf ? page.Number : 1, page.Number)).ToList(), streams));
            }
            foreach (var page in pages)
            {
                var preview = folders.File(job.Id, page.PreviewFile);
                if (!File.Exists(preview))
                    throw new IOException($"The preview page {page.Number} for job {job.Id} is missing.");
                assets.Add(OpenAsset(preview, DocumentAssetKind.Preview, page.Number, streams));
            }

            var pdf = folders.File(job.Id, JobFolders.DocumentPdf);
            if (!File.Exists(pdf))
                throw new IOException($"The archive PDF for job {job.Id} is missing.");
            assets.Add(OpenAsset(pdf, DocumentAssetKind.ArchivePdf,
                pages.Where(p => p.OcrPage is not null)
                    .Select(p => new DocumentFiling.AssetPage(
                        p.OcrPage ?? throw new InvalidDataException($"Source page {p.Number} has no OCR page."),
                        p.Number)).ToList(), streams));

            var filing = new DocumentFiling(
                source,
                vocabulary.OwnerId,
                Text.Clean(draft.Title),
                filingPages,
                assets)
            {
                Summary = draft.Summary.Trim(),
                DocumentDate = string.IsNullOrWhiteSpace(draft.Date) ? null : Dates.ParseIso(draft.Date.Trim()),
                CorrespondentId = vocabulary.CorrespondentId,
                TypeId = vocabulary.TypeId,
                TagIds = vocabulary.TagIds,
                Fields = vocabulary.Fields,
                JobIds = [job.Id],
                ReviewedBy = reviewer,
                ReviewedAt = reviewedAt,
                ReviewChecks = evidence,
            };
            var id = await writer.FileAsync(filing, cancellationToken).ConfigureAwait(false);
            return new(id, reviewer, reviewedAt);
        }
        finally
        {
            foreach (var stream in streams)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    static DocumentFiling.Asset OpenAsset(
        string path,
        DocumentAssetKind kind,
        int documentPageNumber,
        ICollection<Stream> streams) =>
        OpenAsset(path, kind, [new DocumentFiling.AssetPage(1, documentPageNumber)], streams);

    static DocumentFiling.Asset OpenAsset(
        string path,
        DocumentAssetKind kind,
        IReadOnlyList<DocumentFiling.AssetPage> pages,
        ICollection<Stream> streams)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        streams.Add(stream);
        return new(kind, MediaType(path), stream, pages);
    }

    async Task<Vocabulary> ResolveVocabularyAsync(Job job, ReviewDraft draft, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var username = job.User.ToUpperInvariant();
        var owner = await db.Accounts.Where(a => a.NormalizedUsername == username).Select(a => (int?)a.Id)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"The owner of job {job.Id} is not in the account list.");
        var correspondent = await ResolveCorrespondentAsync(db, draft.Correspondent, cancellationToken).ConfigureAwait(false);
        var type = await ResolveTypeAsync(db, draft.DocumentType, cancellationToken).ConfigureAwait(false);
        var tags = new List<int>();
        foreach (var tag in draft.Tags.Select(Text.Clean).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal))
            tags.Add(await ResolveTagAsync(db, tag, cancellationToken).ConfigureAwait(false));
        var fields = new List<DocumentFiling.Field>();
        var context = contexts.Get();
        var definitions = new Dictionary<string, DocumentFieldKind>(StringComparer.Ordinal);
        foreach (var input in draft.Fields.Where(field => field.Value.Trim().Length > 0))
        {
            var kind = FieldKind(input.Name, context);
            if (!definitions.TryAdd(input.Name, kind))
                throw new InvalidDataException($"The review has more than one value for field '{input.Name}'.");
            var id = await ResolveFieldAsync(db, input.Name, kind, cancellationToken).ConfigureAwait(false);
            fields.Add(ParseField(id, kind, input.Value.Trim()));
        }
        return new(owner, correspondent, type, tags, fields);
    }

    static DocumentFiling.Field ParseField(int id, DocumentFieldKind kind, string value)
    {
        var text = value;
        return kind switch
        {
            DocumentFieldKind.Text => new(id, Text: text),
            DocumentFieldKind.Date => new(id, Date: Dates.ParseIso(text)),
            DocumentFieldKind.Money => ParseMoney(id, text),
            _ => throw new InvalidDataException($"Unsupported archive field kind '{kind}'."),
        };
    }

    static DocumentFiling.Field ParseMoney(int id, string value)
    {
        var normalized = PaperlessValues.Amount(value)
            ?? throw new InvalidDataException("The reviewed money value could not be normalised.");
        return new(id, Number: decimal.Parse(normalized[3..], NumberStyles.Number, CultureInfo.InvariantCulture),
            Currency: normalized[..3]);
    }

    static DocumentFieldKind FieldKind(string name, ArchiveContext? context) =>
        ReviewDrafts.FieldType(name, context) switch
        {
            "monetary" => DocumentFieldKind.Money,
            "date" => DocumentFieldKind.Date,
            _ => DocumentFieldKind.Text,
        };

    static async Task<int?> ResolveCorrespondentAsync(KennyDb db, string value, CancellationToken cancellationToken)
    {
        var name = Text.Clean(value);
        if (name.Length == 0)
            return null;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO correspondents (name) VALUES ({name}) ON CONFLICT (name) DO NOTHING", cancellationToken);
        return await db.Set<Correspondent>().Where(c => c.Name == name).Select(c => c.Id).SingleAsync(cancellationToken);
    }

    static async Task<int?> ResolveTypeAsync(KennyDb db, string value, CancellationToken cancellationToken)
    {
        var name = Text.Clean(value);
        if (name.Length == 0)
            return null;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO document_types (name) VALUES ({name}) ON CONFLICT (name) DO NOTHING", cancellationToken);
        return await db.Set<DocumentType>().Where(t => t.Name == name).Select(t => t.Id).SingleAsync(cancellationToken);
    }

    static async Task<int> ResolveTagAsync(KennyDb db, string name, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO document_tags (name) VALUES ({name}) ON CONFLICT (name) DO NOTHING", cancellationToken);
        return await db.Set<DocumentTag>().Where(t => t.Name == name).Select(t => t.Id).SingleAsync(cancellationToken);
    }

    static async Task<int> ResolveFieldAsync(
        KennyDb db, string name, DocumentFieldKind kind, CancellationToken cancellationToken)
    {
        var storedKind = kind.ToString();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO document_fields (name, kind) VALUES ({name}, {storedKind}) ON CONFLICT (name) DO NOTHING",
            cancellationToken);
        var definition = await db.Set<DocumentField>().Where(f => f.Name == name).SingleAsync(cancellationToken);
        if (definition.Kind != kind)
            throw new InvalidDataException($"Archive field '{name}' has a different type.");
        return definition.Id;
    }

    static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    async Task<FiledReview> ReadExistingAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var filed = await db.Documents.Where(d => d.Id == id)
            .Select(d => new { d.Id, d.ReviewedBy, d.ReviewedAt })
            .SingleAsync(cancellationToken);
        return filed is { ReviewedBy: not null, ReviewedAt: not null }
            ? new(filed.Id, filed.ReviewedBy, filed.ReviewedAt.Value)
            : throw new InvalidDataException($"Archive document {id} has no acceptance review.");
    }

    sealed record Vocabulary(
        int OwnerId,
        int? CorrespondentId,
        int? TypeId,
        IReadOnlyList<int> TagIds,
        IReadOnlyList<DocumentFiling.Field> Fields);

    /// <summary>The committed document and the acceptance values to recover in the job row.</summary>
    public sealed record FiledReview(Guid DocumentId, string ReviewedBy, DateTimeOffset ReviewedAt);
}
