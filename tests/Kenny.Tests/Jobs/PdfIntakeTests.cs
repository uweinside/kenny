using Kenny.Core.Documents;
using Kenny.Core.Jobs;

namespace Kenny.Tests.Jobs;

public sealed class PdfIntakeTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Multiple_pdfs_create_independent_jobs_and_enter_the_review_inbox()
    {
        Tools.SkipUnlessPdfToolsAreInstalled();
        await using var kenny = await Harness().StartAsync();
        var firstBytes = SyntheticPdf.Text(
            "Synthetisches erstes Dokument mit genug gut lesbarem Text.",
            "Die zweite Seite hat ebenfalls einen wiederverwendbaren Text.");
        var secondBytes = SyntheticPdf.Text("Ein anderes synthetisches Dokument mit eigenem Text.");

        var first = await IntakeAsync(kenny, "first.pdf", firstBytes);
        var second = await IntakeAsync(kenny, "second.pdf", secondBytes);
        var firstJob = await kenny.WaitForProcessingAsync(first.JobId!);
        var secondJob = await kenny.WaitForProcessingAsync(second.JobId!);

        Assert.NotEqual(firstJob.Id, secondJob.Id);
        Assert.Equal(JobState.Review, firstJob.State);
        Assert.Equal(JobState.Review, secondJob.State);
        Assert.Equal(JobSource.Pdf, firstJob.Source);
        Assert.Equal("first.pdf", firstJob.OriginalFileName);
        Assert.Equal(PageTextEngine.Embedded, firstJob.TextSource);
        Assert.Equal(2, firstJob.Pages);
        Assert.False(first.ExactDuplicate);
        Assert.False(second.ExactDuplicate);
        Assert.Contains(firstJob.Id, (await kenny.GetRequired<JobInbox>().GetAsync(Ct)).Ready.Select(j => j.Id));
        Assert.Contains(secondJob.Id, (await kenny.GetRequired<JobInbox>().GetAsync(Ct)).Ready.Select(j => j.Id));
        var manifest = await kenny.Processor.PagesAsync(firstJob.Id, Ct);
        Assert.All(manifest!, page => Assert.Equal(JobFolders.OriginalPdf, page.OriginalFile));
        Assert.Equal([1, 2], manifest?.Select(page => page.Number));
        Assert.False(kenny.Folders.Exists(firstJob.Id, JobFolders.TesseractText));
        await using var original = await kenny.Archive.OpenOriginalAsync(firstJob.OriginalSha256!, Ct);
        Assert.Equal(firstBytes, await ReadAllAsync(original));
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(kenny.Folders.File(firstJob.Id, JobFolders.OriginalPdf), Ct));

        var draft = await kenny.Drafts.GetOrCreateAsync(firstJob.Id, Ct);
        draft.Title = "Synthetisches Dokument";
        Assert.Equal(DraftSaveStatus.Saved, (await kenny.Drafts.SaveAsync(firstJob.Id, draft, Ct)).Status);
        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(firstJob.Id, "tester", draft.Revision, Ct));
        var accepted = await kenny.Store.GetAsync(firstJob.Id, Ct);
        Assert.Equal(JobState.Done, accepted?.State);
        Assert.NotNull(accepted?.DocumentId);
        var document = await kenny.Documents.GetAsync(accepted.DocumentId.Value, await kenny.TestUserAsync(), Ct);
        Assert.NotNull(document);
        var source = Assert.Single(document.Assets, asset => asset.Kind == DocumentAssetKind.Original);
        Assert.Equal(firstJob.OriginalSha256, source.Sha256);
        Assert.Equal("application/pdf", source.MediaType);
        Assert.Equal([1, 2], source.Pages.Select(page => page.Number));
        Assert.Equal(document.Pages.Select(page => page.Id), source.Pages.Select(page => page.PageId));
        Assert.Equal(2, document.Assets.Count(asset => asset.Kind == DocumentAssetKind.Preview));
        Assert.Equal(document.Pages.Select(page => page.Id),
            Assert.Single(document.Assets, asset => asset.Kind == DocumentAssetKind.ArchivePdf).Pages.Select(page => page.PageId));
        var embedded = await kenny.Folders.ReadTextAsync(firstJob.Id, JobFolders.EmbeddedText, Ct);
        Assert.Equal(embedded, string.Join('\n', document.Pages.Select(page => Assert.Single(page.Texts).Text)).Trim());
        Assert.All(document.Pages, page => Assert.Equal(PageTextEngine.Embedded, Assert.Single(page.Texts).Engine));
    }

    [Fact]
    public async Task Exact_duplicate_is_flagged_without_merging_jobs_or_originals()
    {
        Tools.SkipUnlessPdfToolsAreInstalled();
        await using var kenny = await Harness().StartAsync();
        var bytes = SyntheticPdf.Text("Identische synthetische PDF-Datei mit einer langen Textschicht.");

        var results = await Task.WhenAll(
            IntakeAsync(kenny, "original.pdf", bytes),
            IntakeAsync(kenny, "copy.pdf", bytes));
        var original = results.Single(result => !result.ExactDuplicate);
        var duplicate = results.Single(result => result.ExactDuplicate);

        Assert.NotEqual(original.JobId, duplicate.JobId);
        var first = await kenny.Store.GetAsync(original.JobId!, Ct);
        var copy = await kenny.Store.GetAsync(duplicate.JobId!, Ct);
        Assert.Equal(first?.OriginalSha256, copy?.OriginalSha256);
        Assert.True(copy?.ExactDuplicate);
        Assert.Single(Directory.GetFiles(Path.Combine(kenny.ArchiveRoot, "originals")));
    }

    [Fact]
    public async Task Bad_pdf_does_not_block_a_valid_sibling()
    {
        Tools.SkipUnlessPdfToolsAreInstalled();
        await using var kenny = await Harness().StartAsync();

        var bad = await IntakeAsync(kenny, "bad.pdf", "%PDF broken"u8.ToArray());
        var good = await IntakeAsync(kenny, "good.pdf",
            SyntheticPdf.Text("Das synthetische Geschwisterdokument ist vollständig lesbar."));

        Assert.Equal(PdfIntakeProblem.InvalidPdf, bad.Problem);
        Assert.Null(bad.JobId);
        Assert.NotNull(good.JobId);
        Assert.Equal(JobState.Review, (await kenny.WaitForProcessingAsync(good.JobId!)).State);
    }

    [Fact]
    public async Task Pdf_without_a_good_text_layer_uses_ocr_fallback()
    {
        Tools.SkipUnlessPdfToolsAreInstalled();
        Tools.SkipUnlessOcrToolsAreInstalled();
        await using var kenny = await Harness().StartAsync();
        var blank = SyntheticPdf.Text("");

        var intake = await IntakeAsync(kenny, "scan.pdf", blank);
        var job = await kenny.WaitForProcessingAsync(intake.JobId!);

        Assert.Equal(JobState.Review, job.State);
        Assert.Equal(PageTextEngine.Tesseract, job.TextSource);
        Assert.True(kenny.Folders.Exists(job.Id, JobFolders.TesseractText));
        Assert.True(kenny.Folders.Exists(job.Id, JobFolders.TesseractPagesJson));
        Assert.False(kenny.Folders.Exists(job.Id, JobFolders.EmbeddedText));
        Assert.NotEqual(blank, await File.ReadAllBytesAsync(kenny.Folders.File(job.Id, JobFolders.DocumentPdf), Ct));

        var draft = await kenny.Drafts.GetOrCreateAsync(job.Id, Ct);
        draft.Title = "Synthetischer Scan";
        Assert.Equal(DraftSaveStatus.Saved, (await kenny.Drafts.SaveAsync(job.Id, draft, Ct)).Status);
        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(job.Id, "tester", draft.Revision, Ct));
        var accepted = await kenny.Store.GetAsync(job.Id, Ct);
        Assert.NotNull(accepted?.DocumentId);
        var document = await kenny.Documents.GetAsync(accepted.DocumentId.Value, await kenny.TestUserAsync(), Ct);
        Assert.NotNull(document);
        Assert.Equal(job.OriginalSha256, Assert.Single(document.Assets, asset => asset.Kind == DocumentAssetKind.Original).Sha256);
        Assert.All(document.Pages, page => Assert.Equal(PageTextEngine.Tesseract, Assert.Single(page.Texts).Engine));
    }

    [Fact]
    public async Task Missing_pdf_original_keeps_review_retryable_without_filing_rendered_pages_as_originals()
    {
        Tools.SkipUnlessPdfToolsAreInstalled();
        await using var kenny = await Harness().StartAsync();
        var bytes = SyntheticPdf.Text("Synthetischer Text für die wiederholbare Annahme einer PDF-Datei.");
        var intake = await IntakeAsync(kenny, "retry.pdf", bytes);
        var job = await kenny.WaitForProcessingAsync(intake.JobId!);
        var draft = await kenny.Drafts.GetOrCreateAsync(job.Id, Ct);
        draft.Title = "Synthetisches Dokument";
        Assert.Equal(DraftSaveStatus.Saved, (await kenny.Drafts.SaveAsync(job.Id, draft, Ct)).Status);
        kenny.Folders.Remove(job.Id, JobFolders.OriginalPdf);

        Assert.Equal(JobCommandResult.FilingFailed, await kenny.Runner.AcceptAsync(job.Id, "tester", draft.Revision, Ct));
        var failed = await kenny.Store.GetAsync(job.Id, Ct);
        Assert.Equal(JobState.Review, failed?.State);
        Assert.Null(failed?.DocumentId);
        Assert.NotNull(await kenny.Drafts.GetAsync(job.Id, Ct));
        Assert.NotEmpty(kenny.Folders.Pages(job.Id));

        await kenny.Folders.WriteAsync(job.Id, JobFolders.OriginalPdf, bytes, Ct);
        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(job.Id, "tester", draft.Revision, Ct));
        Assert.Equal(JobState.Done, (await kenny.Store.GetAsync(job.Id, Ct))?.State);
    }

    static JobHarness Harness() => new(null, o =>
    {
        o.Mistral.DailyLimitUsd = 0;
        o.Context.File = JobHarness.ParityContext;
    });

    static async Task<PdfIntakeResult> IntakeAsync(JobHarness kenny, string file, byte[] bytes)
    {
        await using var stream = new MemoryStream(bytes, writable: false);
        return await kenny.PdfIntake.IntakeAsync("tester", file, bytes.Length, stream, Ct);
    }

    static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }
}
