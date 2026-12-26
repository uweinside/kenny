using System.Text.Json;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Imaging;
using Kenny.Core.Ocr;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Jobs;

/// <summary>Prepares one PDF as an independent job. A failure is contained to this file.</summary>
public sealed partial class PdfIntake(
    JobRunner runner,
    JobFolders folders,
    ArchiveBlobStore blobs,
    PdfTools pdf,
    IOptions<KennyOptions> options,
    TimeProvider time,
    ILogger<PdfIntake> logger)
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public async Task<PdfIntakeResult> IntakeAsync(
        string user,
        string fileName,
        long length,
        Stream source,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentNullException.ThrowIfNull(source);
        LogIntakeStarted(length);
        var name = Path.GetFileName(fileName).Trim();
        if (name.Length == 0)
            return new PdfIntakeResult(fileName, null, false, PdfIntakeProblem.NoFile);
        if (!string.Equals(Path.GetExtension(name), ".pdf", StringComparison.OrdinalIgnoreCase))
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.NotPdf);
        if (length > options.Value.Jobs.PdfMaxBytes)
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.TooLarge);

        var id = JobFolders.NewId();
        folders.Create(id);
        try
        {
            await using (var limited = new LimitedReadStream(source, options.Value.Jobs.PdfMaxBytes))
                await folders.WriteStreamAsync(id, JobFolders.OriginalPdf, limited, cancellationToken).ConfigureAwait(false);

            var original = folders.File(id, JobFolders.OriginalPdf);
            var pages = await pdf.PageCountAsync(original, cancellationToken).ConfigureAwait(false);
            var text = await pdf.TextAsync(original, pages, cancellationToken).ConfigureAwait(false);
            var embedded = text.All(IsUsable);
            await PreparePagesAsync(id, original, pages, cancellationToken).ConfigureAwait(false);
            if (embedded)
                await PrepareEmbeddedAsync(id, original, text, cancellationToken).ConfigureAwait(false);

            string digest;
            await using (var stream = File.OpenRead(original))
                digest = await blobs.StoreOriginalAsync(stream, cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var job = new Job
            {
                Id = id,
                User = user,
                Scanner = "PDF upload",
                Preset = "pdf",
                Mode = ScanMode.PageByPage,
                Source = JobSource.Pdf,
                State = JobState.Processing,
                Step = ProcessingStep.Waiting,
                Pages = pages,
                OriginalFileName = name,
                OriginalSha256 = digest,
                Created = now,
                Updated = now,
            };
            var queued = await runner.EnqueuePdfAsync(job, cancellationToken).ConfigureAwait(false);
            LogAccepted(id, pages, queued.ExactDuplicate);
            return new PdfIntakeResult(name, id, queued.ExactDuplicate, null);
        }
        catch (PdfUploadTooLargeException)
        {
            folders.Delete(id);
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.TooLarge);
        }
        catch (TooManyPdfPagesException)
        {
            folders.Delete(id);
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.TooManyPages);
        }
        catch (InvalidPdfException)
        {
            folders.Delete(id);
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.InvalidPdf);
        }
        catch (ToolMissingException)
        {
            folders.Delete(id);
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.ToolMissing);
        }
        catch (OperationCanceledException)
        {
            folders.Delete(id);
            throw;
        }
        catch (Exception ex)
        {
            LogFailed(ex.GetType().Name);
            folders.Delete(id);
            return new PdfIntakeResult(name, null, false, PdfIntakeProblem.Error);
        }
    }

    async Task PreparePagesAsync(string id, string original, int count, CancellationToken cancellationToken)
    {
        var pages = new List<EnhancedPage>(count);
        for (var page = 1; page <= count; page++)
        {
            var rendered = await pdf.RenderPageAsync(original, page, cancellationToken).ConfigureAwait(false);
            try
            {
                await using var stream = File.OpenRead(rendered);
                await folders.WritePageAsync(id, page, await ReadAllAsync(stream, cancellationToken).ConfigureAwait(false),
                    "image/jpeg", cancellationToken).ConfigureAwait(false);
                pages.Add(new EnhancedPage(page, 0, false, 0, false)
                {
                    OriginalFile = JobFolders.OriginalPdf,
                    PreviewFile = JobFolders.EnhancedPage(page),
                    OcrPage = page,
                });
            }
            finally
            {
                File.Delete(rendered);
            }
            var source = folders.Page(id, page) ?? throw new InvalidOperationException("Rendered PDF page was not committed.");
            var preview = folders.TemporaryFile(id, ".jpg");
            File.Copy(source, preview);
            folders.MoveInto(id, preview, JobFolders.EnhancedPage(page));
        }
        await folders.WriteAsync(id, JobFolders.PagesJson,
            JsonSerializer.SerializeToUtf8Bytes(pages, Json), cancellationToken).ConfigureAwait(false);
    }

    async Task PrepareEmbeddedAsync(string id, string original, IReadOnlyList<string> text, CancellationToken cancellationToken)
    {
        var pages = text.Select((value, index) => new OcrPage(index + 1, index + 1, value)).ToList();
        await folders.WriteAsync(id, JobFolders.EmbeddedPagesJson,
            JsonSerializer.SerializeToUtf8Bytes(pages, Json), cancellationToken).ConfigureAwait(false);
        await folders.WriteTextAsync(id, JobFolders.EmbeddedText,
            string.Join('\n', text).Trim(), cancellationToken).ConfigureAwait(false);
        await using var stream = File.OpenRead(original);
        await folders.WriteStreamAsync(id, JobFolders.DocumentPdf, stream, cancellationToken).ConfigureAwait(false);
    }

    static bool IsUsable(string page) => page.Count(char.IsLetterOrDigit) >= 20;

    static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "PDF intake {JobId}: queued {Pages} pages, exact duplicate {Duplicate}")]
    partial void LogAccepted(string jobId, int pages, bool duplicate);

    [LoggerMessage(Level = LogLevel.Error, Message = "PDF intake failed for an uploaded file ({ErrorType})")]
    partial void LogFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "PDF intake started: length {Length}")]
    partial void LogIntakeStarted(long length);
}
