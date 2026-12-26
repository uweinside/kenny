using System.Diagnostics;
using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Imaging;
using Kenny.Core.Ocr;
using Kenny.Core.Tags;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Jobs;

/// <summary>
/// Turns a job's scanned pages into the PDF and the OCR text for the AI: enhancement, <c>ocrmypdf</c> with
/// Tesseract, then Mistral OCR if the engine asks for it and the spending limits allow (docs/design.md, "OCR").
/// Each step writes its result before the next starts and is skipped when that result exists, so a restart resumes.
/// </summary>
public sealed partial class JobProcessor(
    JobStore store,
    JobFolders folders,
    PageEnhancer enhancer,
    OcrMyPdf ocrmypdf,
    MistralOcrClient mistral,
    MetadataAnalyzer analyzer,
    TagAnalyzer tagAnalyzer,
    TagProposalService tagProposals,
    ArchiveContextProvider contexts,
    TagStore tags,
    Spending spending,
    IOptionsMonitor<KennyOptions> options,
    ILogger<JobProcessor> logger)
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Processes a job in <see cref="JobState.Processing"/>; it ends in <see cref="JobState.Review"/> or <see cref="JobState.Failed"/>.</summary>
    public async Task ProcessAsync(string jobId, CancellationToken cancellationToken)
    {
        LogProcessingRequested(jobId);
        var job = await store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is not { State: JobState.Processing })
        {
            LogProcessingSkipped(jobId);
            return;
        }
        LogProcessingStarted(jobId, job.Source, job.Pages, job.Preset);
        try
        {
            var pages = await EnhanceAsync(job, cancellationToken).ConfigureAwait(false);
            if (pages is null)
                return;
            if (await ReuseEmbeddedTextAsync(job, cancellationToken).ConfigureAwait(false) is false)
            {
                if (!await TesseractAsync(job, pages, cancellationToken).ConfigureAwait(false))
                    return;
            }
            await MistralAsync(job, cancellationToken).ConfigureAwait(false);
            await AnalyseAsync(job, cancellationToken).ConfigureAwait(false);
            await store.UpdateAsync(jobId, j =>
            {
                j.State = JobState.Review;
                j.Step = null;
            }, cancellationToken).ConfigureAwait(false);
            var blank = pages.Count(p => p.Blank);
            LogReady(jobId, pages.Count - blank, blank);
        }
        catch (ToolMissingException ex)
        {
            LogToolMissing(jobId, ex.Tool);
            await FailAsync(jobId, ProcessingProblem.ToolMissing).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Processing runs detached from any request, so this is the last place to record the failure.
            LogError(jobId, ex.GetType().Name);
            await FailAsync(jobId, ProcessingProblem.Error).ConfigureAwait(false);
        }
    }

    /// <summary>The enhancement record of a job, or null before enhancement.</summary>
    public async Task<IReadOnlyList<EnhancedPage>?> PagesAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!folders.Exists(jobId, JobFolders.PagesJson))
            return null;
        await using var stream = File.OpenRead(folders.File(jobId, JobFolders.PagesJson));
        var pages = await JsonSerializer.DeserializeAsync<List<EnhancedPage>>(stream, Json, cancellationToken).ConfigureAwait(false);
        return pages is null ? null : PageMappings.Identify(pages, folders.Pages(jobId));
    }

    /// <summary>The OCR page texts and their source-page references for <paramref name="engine"/>.</summary>
    public Task<IReadOnlyList<OcrPage>?> OcrPagesAsync(string jobId, OcrEngine engine, CancellationToken cancellationToken) =>
        OcrPagesAsync(jobId, engine switch
        {
            OcrEngine.Tesseract => Documents.PageTextEngine.Tesseract,
            OcrEngine.Mistral => Documents.PageTextEngine.Mistral,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Not one OCR engine."),
        }, cancellationToken);

    /// <summary>The retained page texts and source-page references, including a PDF's embedded text layer.</summary>
    public async Task<IReadOnlyList<OcrPage>?> OcrPagesAsync(
        string jobId, Documents.PageTextEngine engine, CancellationToken cancellationToken)
    {
        var name = engine switch
        {
            Documents.PageTextEngine.Tesseract => JobFolders.TesseractPagesJson,
            Documents.PageTextEngine.Mistral => JobFolders.MistralPagesJson,
            Documents.PageTextEngine.Embedded => JobFolders.EmbeddedPagesJson,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Not one page text engine."),
        };
        if (!folders.Exists(jobId, name))
            return null;
        await using var stream = File.OpenRead(folders.File(jobId, name));
        return await JsonSerializer.DeserializeAsync<List<OcrPage>>(stream, Json, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The metadata proposal of a job with the local checks run on it (docs/design.md, "Local checks"), or null without one.
    /// The checks are cheap and run again on each read, so a corrected context or tag definition applies at once.
    /// </summary>
    public async Task<Proposal?> ProposalAsync(string jobId, CancellationToken cancellationToken)
    {
        var json = await folders.ReadTextAsync(jobId, JobFolders.AiReply, cancellationToken).ConfigureAwait(false);
        if (json is null)
            return null;
        var reply = ModelReply.Parse(json);
        var text = await folders.ReadTextAsync(jobId, JobFolders.EmbeddedText, cancellationToken).ConfigureAwait(false)
            ?? await folders.ReadTextAsync(jobId, JobFolders.MistralText, cancellationToken).ConfigureAwait(false)
            ?? await folders.ReadTextAsync(jobId, JobFolders.TesseractText, cancellationToken).ConfigureAwait(false)
            ?? "";
        var context = contexts.Get();
        if (context is null)
            return new Proposal(reply, null);
        var catalog = await tags.CatalogForJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        var tagJson = await folders.ReadTextAsync(jobId, JobFolders.AiTagReply, cancellationToken).ConfigureAwait(false);
        var tagDecisions = tagJson is null
            ? []
            : await tagProposals.DecideAsync(jobId, text, reply, TaggingReply.Read(tagJson), catalog, cancellationToken)
                .ConfigureAwait(false);
        return new Proposal(reply, Rules.Reviewer.Review(reply, text, context, catalog, tagDecisions), tagJson is not null);
    }

    async Task<IReadOnlyList<EnhancedPage>?> EnhanceAsync(Job job, CancellationToken cancellationToken)
    {
        if (await PagesAsync(job.Id, cancellationToken).ConfigureAwait(false) is { } done)
        {
            LogEnhancementReused(job.Id, done.Count);
            return done;
        }
        await SetStepAsync(job.Id, ProcessingStep.Enhancing, cancellationToken).ConfigureAwait(false);
        var scans = folders.Pages(job.Id);
        if (scans.Any(f => Path.GetExtension(f) is not (".jpg" or ".png")))
        {
            await FailAsync(job.Id, ProcessingProblem.UnsupportedPageFormat).ConfigureAwait(false);
            return null;
        }
        var removeBlank = options.CurrentValue.Presets
            .FirstOrDefault(p => string.Equals(p.Id, job.Preset, StringComparison.OrdinalIgnoreCase))?.RemoveBlankPages ?? false;
        var started = Stopwatch.GetTimestamp();
        var pages = new List<EnhancedPage>();
        for (var i = 0; i < scans.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var temp = folders.TemporaryFile(job.Id, ".jpg");
            var page = enhancer.Enhance(scans[i], temp, i + 1);
            folders.MoveInto(job.Id, temp, JobFolders.EnhancedPage(i + 1));
            pages.Add(removeBlank ? page : page with { Blank = false });
        }
        // A job of blank pages only keeps them all: an empty PDF helps no one.
        if (pages.All(p => p.Blank))
            pages = [.. pages.Select(p => p with { Blank = false })];
        pages = [.. PageMappings.Identify(pages, scans)];
        await folders.WriteAsync(job.Id, JobFolders.PagesJson, JsonSerializer.SerializeToUtf8Bytes(pages, Json), cancellationToken).ConfigureAwait(false);
        var blank = pages.Count(p => p.Blank);
        await store.UpdateAsync(job.Id, j => j.BlankPages = blank, cancellationToken).ConfigureAwait(false);
        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var deskewed = pages.Count(p => p.Deskewed);
        LogEnhanced(job.Id, pages.Count, deskewed, blank, elapsed);
        return pages;
    }

    async Task<bool> TesseractAsync(Job job, IReadOnlyList<EnhancedPage> pages, CancellationToken cancellationToken)
    {
        if (folders.Exists(job.Id, JobFolders.DocumentPdf)
            && folders.Exists(job.Id, JobFolders.TesseractText)
            && folders.Exists(job.Id, JobFolders.TesseractPagesJson))
            return true;
        await SetStepAsync(job.Id, ProcessingStep.Tesseract, cancellationToken).ConfigureAwait(false);
        var images = pages.Where(p => !p.Blank).Select(p => folders.File(job.Id, JobFolders.EnhancedPage(p.Number))).ToList();
        var input = folders.TemporaryFile(job.Id, ".pdf");
        var output = folders.TemporaryFile(job.Id, ".pdf");
        var sidecar = folders.TemporaryFile(job.Id, ".txt");
        try
        {
            var started = Stopwatch.GetTimestamp();
            OcrMyPdf.BuildImagePdf(images, input);
            var result = await ocrmypdf.RunAsync(input, output, sidecar, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                LogTesseractFailed(job.Id, result.ExitCode, result.TimedOut);
                await FailAsync(job.Id, ProcessingProblem.TesseractFailed).ConfigureAwait(false);
                return false;
            }
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var sidecarText = await File.ReadAllTextAsync(sidecar, cancellationToken).ConfigureAwait(false);
            var ocrPages = PageMappings.Tesseract(sidecarText, pages);
            // The combined file keeps its existing shape for AI and OmNom parity; page boundaries stay in the JSON record.
            var text = sidecarText.Replace('\f', '\n').Trim();
            await folders.WriteAsync(job.Id, JobFolders.TesseractPagesJson, JsonSerializer.SerializeToUtf8Bytes(ocrPages, Json), cancellationToken).ConfigureAwait(false);
            await folders.WriteTextAsync(job.Id, JobFolders.TesseractText, text, cancellationToken).ConfigureAwait(false);
            folders.MoveInto(job.Id, output, JobFolders.DocumentPdf);
            await store.UpdateAsync(job.Id, j =>
            {
                j.TesseractCharacters = text.Length;
                j.TesseractMs = elapsed;
                j.TextSource = Documents.PageTextEngine.Tesseract;
            }, cancellationToken).ConfigureAwait(false);
            LogTesseract(job.Id, images.Count, text.Length, elapsed);
            return true;
        }
        finally
        {
            foreach (var temp in new[] { input, output, sidecar })
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }
    }

    async Task<bool> ReuseEmbeddedTextAsync(Job job, CancellationToken cancellationToken)
    {
        if (job.Source != JobSource.Pdf || !folders.Exists(job.Id, JobFolders.EmbeddedText)
            || !folders.Exists(job.Id, JobFolders.EmbeddedPagesJson))
            return false;
        var text = await folders.ReadTextAsync(job.Id, JobFolders.EmbeddedText, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The embedded PDF text disappeared.");
        if (!folders.Exists(job.Id, JobFolders.DocumentPdf))
        {
            await using var original = File.OpenRead(folders.File(job.Id, JobFolders.OriginalPdf));
            await folders.WriteStreamAsync(job.Id, JobFolders.DocumentPdf, original, cancellationToken).ConfigureAwait(false);
        }
        await store.UpdateAsync(job.Id, j =>
        {
            j.TextSource = Documents.PageTextEngine.Embedded;
            j.TesseractCharacters = 0;
            j.TesseractMs = 0;
        }, cancellationToken).ConfigureAwait(false);
        LogEmbedded(job.Id, text.Length);
        return true;
    }

    async Task MistralAsync(Job job, CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var embedded = await folders.ReadTextAsync(job.Id, JobFolders.EmbeddedText, cancellationToken).ConfigureAwait(false);
        if (embedded is not null)
            return;
        if (settings.Ocr.Engine == OcrEngine.Tesseract
            || folders.Exists(job.Id, JobFolders.MistralText) && folders.Exists(job.Id, JobFolders.MistralPagesJson))
            return;
        var current = await store.GetAsync(job.Id, cancellationToken).ConfigureAwait(false);
        if (current?.MistralProblem is not null)
            return;

        await SetStepAsync(job.Id, ProcessingStep.MistralOcr, cancellationToken).ConfigureAwait(false);
        var pdf = await File.ReadAllBytesAsync(folders.File(job.Id, JobFolders.DocumentPdf), cancellationToken).ConfigureAwait(false);
        var pages = job.Pages - (current?.BlankPages ?? 0);
        var estimate = pages * settings.Mistral.OcrPricePerPageUsd;
        var reservation = await spending.ReserveAsync(
            AiTaskSource.ForJob(job.Id),
            null,
            "Mistral",
            settings.Mistral.OcrModel,
            CostKind.Ocr,
            pages,
            estimate,
            cancellationToken).ConfigureAwait(false);
        if (reservation is null)
        {
            LogLimit(job.Id, estimate);
            await store.UpdateAsync(job.Id, j => j.MistralProblem = MistralOcrProblem.DailyLimit, cancellationToken).ConfigureAwait(false);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        MistralOcrResult result;
        try
        {
            result = await mistral.ReadAsync(pdf, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A request may have reached the provider, so the conservative reservation remains counted.
            throw;
        }
        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var outcomeUnknown = result.Pages == 0 && result.Problem is MistralOcrProblem.Unreachable or MistralOcrProblem.InvalidResponse;
        var cost = outcomeUnknown ? reservation.EstimateUsd : result.Pages * settings.Mistral.OcrPricePerPageUsd;
        if (!outcomeUnknown)
            await spending.SettleAsync(reservation, result.Pages, cost, cancellationToken).ConfigureAwait(false);
        if (result.PageTexts is { Count: > 0 })
        {
            var sourcePages = await PagesAsync(job.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Mistral OCR ran before the page manifest existed.");
            if (result.PageTexts.Count == sourcePages.Count(p => !p.Blank)
                && result.PageTexts.Select(p => p.Number).SequenceEqual(Enumerable.Range(1, result.PageTexts.Count)))
            {
                var ocrPages = PageMappings.Mistral(result.PageTexts, sourcePages);
                await folders.WriteAsync(job.Id, JobFolders.MistralPagesJson, JsonSerializer.SerializeToUtf8Bytes(ocrPages, Json), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = result with { Text = null, Problem = MistralOcrProblem.InvalidResponse };
            }
        }
        if (result.Text is { } text)
            await folders.WriteTextAsync(job.Id, JobFolders.MistralText, text, cancellationToken).ConfigureAwait(false);
        await store.UpdateAsync(job.Id, j =>
        {
            j.MistralPages = result.Pages;
            j.MistralMs = elapsed;
            j.MistralCharacters = result.Text?.Length ?? 0;
            j.CostMicroUsd += (long)Math.Ceiling(cost * 1_000_000m);
            j.MistralProblem = result.Problem;
            j.TextSource = result.Text is null
                ? Documents.PageTextEngine.Tesseract
                : Documents.PageTextEngine.Mistral;
        }, cancellationToken).ConfigureAwait(false);
        LogMistral(job.Id, result.Pages, result.Text?.Length ?? 0, elapsed, cost, result.Problem);
    }

    // The AI reads Mistral's text when there is one, otherwise Tesseract's (decision 18).
    async Task AnalyseAsync(Job job, CancellationToken cancellationToken)
    {
        if (folders.Exists(job.Id, JobFolders.AiReply))
        {
            if (!folders.Exists(job.Id, JobFolders.AiTagReply))
                await RetagAsync(job.Id, cancellationToken).ConfigureAwait(false);
            return;
        }
        var current = await store.GetAsync(job.Id, cancellationToken).ConfigureAwait(false);
        if (current?.AnalysisProblem is not null)
            return;
        await SetStepAsync(job.Id, ProcessingStep.Analysing, cancellationToken).ConfigureAwait(false);
        var text = await folders.ReadTextAsync(job.Id, JobFolders.EmbeddedText, cancellationToken).ConfigureAwait(false)
            ?? await folders.ReadTextAsync(job.Id, JobFolders.MistralText, cancellationToken).ConfigureAwait(false)
            ?? await folders.ReadTextAsync(job.Id, JobFolders.TesseractText, cancellationToken).ConfigureAwait(false)
            ?? "";
        var started = Stopwatch.GetTimestamp();
        var result = await analyzer.AnalyseAsync(job.Id, text, cancellationToken).ConfigureAwait(false);
        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (result.ReplyJson is { } reply)
            await folders.WriteTextAsync(job.Id, JobFolders.AiReply, reply, cancellationToken).ConfigureAwait(false);
        await store.UpdateAsync(job.Id, j =>
        {
            j.AnalysisProblem = result.Problem;
            j.PromptVersion = MetadataPrompt.Version;
            j.ChatPromptTokens += result.Usage.PromptTokens;
            j.ChatCompletionTokens += result.Usage.CompletionTokens;
            j.ChatMs += elapsed;
            j.CostMicroUsd += (long)Math.Ceiling(result.CostUsd * 1_000_000m);
        }, cancellationToken).ConfigureAwait(false);
        if (result.ReplyJson is not null)
            await RetagAsync(job.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs only the tag task from the stored OCR and metadata reply. It never repeats OCR or the metadata request. The
    /// previous tag reply stays until a new one replaces it, and why a run failed is kept on the job.
    /// </summary>
    public async Task<TagAnalysisResult> RetagAsync(string jobId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        var metadata = await folders.ReadTextAsync(jobId, JobFolders.AiReply, cancellationToken).ConfigureAwait(false);
        if (metadata is null)
            return new(null, AnalysisProblem.NoText, ChatUsage.None, 0, 0);
        var text = await OcrTextAsync(jobId, cancellationToken).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var result = await tagAnalyzer.AnalyseAsync(jobId, text, ModelReply.Parse(metadata), cancellationToken).ConfigureAwait(false);
        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var written = folders.TemporaryFile(jobId, ".json");
        try
        {
            if (result.ReplyJson is { } reply)
                await File.WriteAllTextAsync(written, reply, cancellationToken).ConfigureAwait(false);
            await store.UpdateAsync(jobId, j =>
            {
                // While the row is locked, so that an export never takes the new reply for a part of the unchanged job.
                if (result.ReplyJson is not null)
                    folders.MoveInto(jobId, written, JobFolders.AiTagReply);
                j.TagProblem = result.Problem;
                j.ChatPromptTokens += result.Usage.PromptTokens;
                j.ChatCompletionTokens += result.Usage.CompletionTokens;
                j.ChatMs += elapsed;
                j.CostMicroUsd += (long)Math.Ceiling(result.CostUsd * 1_000_000m);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(written))
                File.Delete(written);
        }
        return result;
    }

    async Task<string> OcrTextAsync(string jobId, CancellationToken cancellationToken) =>
        await folders.ReadTextAsync(jobId, JobFolders.EmbeddedText, cancellationToken).ConfigureAwait(false)
        ?? await folders.ReadTextAsync(jobId, JobFolders.MistralText, cancellationToken).ConfigureAwait(false)
        ?? await folders.ReadTextAsync(jobId, JobFolders.TesseractText, cancellationToken).ConfigureAwait(false)
        ?? "";

    Task<Job?> SetStepAsync(string jobId, ProcessingStep step, CancellationToken cancellationToken) =>
        store.UpdateAsync(jobId, j => j.Step = step, cancellationToken);

    Task<Job?> FailAsync(string jobId, ProcessingProblem problem) =>
        store.UpdateAsync(jobId, j =>
        {
            j.State = JobState.Failed;
            j.Step = null;
            j.ProcessingProblem = problem;
        }, CancellationToken.None);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: enhanced {Pages} pages ({Deskewed} deskewed, {Blank} blank) in {ElapsedMs} ms")]
    partial void LogEnhanced(string jobId, int pages, int deskewed, int blank, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: Tesseract read {Pages} pages, {Characters} characters, in {ElapsedMs} ms")]
    partial void LogTesseract(string jobId, int pages, int characters, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: reused {Characters} characters from the PDF text layer")]
    partial void LogEmbedded(string jobId, int characters);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: ocrmypdf failed with exit code {ExitCode}, timed out {TimedOut}")]
    partial void LogTesseractFailed(string jobId, int exitCode, bool timedOut);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: Mistral OCR read {Pages} pages, {Characters} characters, in {ElapsedMs} ms, estimated {CostUsd} USD, problem {Problem}")]
    partial void LogMistral(string jobId, int pages, int characters, long elapsedMs, decimal costUsd, MistralOcrProblem? problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: Mistral OCR skipped, an estimate of {EstimateUsd} USD does not fit under today's limit")]
    partial void LogLimit(string jobId, decimal estimateUsd);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: ready for review with {Pages} pages, {Blank} blank pages left out")]
    partial void LogReady(string jobId, int pages, int blank);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: required tool {Tool} is missing")]
    partial void LogToolMissing(string jobId, string tool);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: processing failed unexpectedly ({ErrorType})")]
    partial void LogError(string jobId, string errorType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Processing requested for job {JobId}")]
    partial void LogProcessingRequested(string jobId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Processing skipped for job {JobId}: not in Processing state")]
    partial void LogProcessingSkipped(string jobId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Processing started for job {JobId}: source {Source}, pages {Pages}, preset {Preset}")]
    partial void LogProcessingStarted(string jobId, JobSource source, int pages, string preset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Job {JobId}: enhancement reused existing page manifest with {Pages} pages")]
    partial void LogEnhancementReused(string jobId, int pages);
}
