using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.FakeScanner;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Kenny.Tests.Jobs;

public sealed class JobRunnerTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Stop_after_explicit_disposal_is_safe()
    {
        await using var kenny = await new JobHarness().StartAsync();

        kenny.Runner.Dispose();

        await ((IHostedService)kenny.Runner).StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Page_by_page_scans_one_page_per_command_and_rescan_replaces_the_last()
    {
        await using var kenny = await new JobHarness().StartAsync();

        var id = await kenny.StartJobAsync();
        var job = await kenny.WaitForScanAsync(id);
        Assert.Equal(1, job.Pages);
        Assert.Null(job.ScanProblem);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.ScanAsync(id, ScanAction.Next, Ct));
        Assert.Equal(2, (await kenny.WaitForScanAsync(id)).Pages);
        var second = File.GetLastWriteTimeUtc(kenny.Folders.Page(id, 2)!); // Page 2 was just checked to exist.

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.ScanAsync(id, ScanAction.Rescan, Ct));
        job = await kenny.WaitForScanAsync(id);
        Assert.Equal(2, job.Pages);
        Assert.Equal(["page-001.jpg", "page-002.jpg"], kenny.Folders.Pages(id).Select(Path.GetFileName));
        Assert.True(File.GetLastWriteTimeUtc(kenny.Folders.Page(id, 2)!) >= second); // Rescan rewrote page 2.
    }

    [Fact]
    public async Task Duplex_job_stores_both_sides_of_every_sheet()
    {
        await using var kenny = await new JobHarness(null, null, ("PagesInFeeder", "2")).StartAsync();

        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync(JobHarness.Duplex));

        Assert.Equal(4, job.Pages);
        Assert.Null(job.ScanProblem);
        Assert.NotEqual(JobState.Scanning, job.State);
    }

    [Fact]
    public async Task Simplex_job_stores_one_page_per_sheet_and_moves_to_processing()
    {
        await using var kenny = await new JobHarness(null, null, ("Duplex", "false"), ("PagesInFeeder", "2")).StartAsync();

        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync(JobHarness.Simplex));

        Assert.Equal(2, job.Pages);
        Assert.Null(job.ScanProblem);
        Assert.NotEqual(JobState.Scanning, job.State);
        Assert.Equal(["page-001.jpg", "page-002.jpg"], kenny.Folders.Pages(job.Id).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Simplex_jam_keeps_pages_and_refuses_rescan()
    {
        await using var kenny = await new JobHarness(null, null, ("Duplex", "false"), ("JamAfterPage", "1")).StartAsync();
        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync(JobHarness.Simplex));

        Assert.Equal(ScanProblem.PaperJam, job.ScanProblem);
        Assert.Equal(JobState.Scanning, job.State);
        Assert.Single(kenny.Folders.Pages(job.Id));
        Assert.Equal(JobCommandResult.NothingToRescan, await kenny.Runner.ScanAsync(job.Id, ScanAction.Rescan, Ct));
    }

    [Fact]
    public async Task Simplex_retry_appends_remaining_sheets_to_a_partial_capture()
    {
        await using var kenny = await new JobHarness(null, null, ("Duplex", "false"), ("PagesInFeeder", "2")).StartAsync();
        var job = await Seed(kenny, scanning: false, updated: DateTimeOffset.UtcNow, pages: 1,
            preset: JobHarness.Simplex, mode: ScanMode.Simplex);
        var firstPage = FakePages.Jpeg(1, 300, "RGB24");
        await kenny.Folders.WritePageAsync(job.Id, 1, firstPage, "image/jpeg", Ct);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.ScanAsync(job.Id, ScanAction.Next, Ct));
        var resumed = await kenny.WaitForScanAsync(job.Id);

        Assert.Equal(3, resumed.Pages);
        Assert.Null(resumed.ScanProblem);
        Assert.NotEqual(JobState.Scanning, resumed.State);
        Assert.Equal(firstPage, await File.ReadAllBytesAsync(kenny.Folders.Pages(job.Id)[0], Ct));
        Assert.Equal(["page-001.jpg", "page-002.jpg", "page-003.jpg"], kenny.Folders.Pages(job.Id).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Rescan_is_refused_for_duplex_jobs()
    {
        await using var kenny = await new JobHarness(null, null, ("JamAfterPage", "1")).StartAsync();
        var id = await kenny.StartJobAsync(JobHarness.Duplex);
        await kenny.WaitForScanAsync(id);

        Assert.Equal(JobCommandResult.NothingToRescan, await kenny.Runner.ScanAsync(id, ScanAction.Rescan, Ct));
    }

    [Theory]
    [InlineData(JobHarness.Simplex)]
    [InlineData(JobHarness.Duplex)]
    public async Task Empty_feeder_leaves_the_job_open_without_pages(string preset)
    {
        await using var kenny = await new JobHarness(null, null, ("PagesInFeeder", "0")).StartAsync();

        var id = await kenny.StartJobAsync(preset);
        var job = await kenny.WaitForScanAsync(id);

        Assert.Equal(ScanProblem.FeederEmpty, job.ScanProblem);
        Assert.Equal(JobState.Scanning, job.State);
        Assert.Equal(JobCommandResult.NoPages, await kenny.Runner.FinishScanningAsync(id, Ct));
    }

    [Fact]
    public async Task Paper_jam_keeps_the_pages_received_so_far()
    {
        await using var kenny = await new JobHarness(null, null, ("JamAfterPage", "1")).StartAsync();

        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync(JobHarness.Duplex));

        Assert.Equal(ScanProblem.PaperJam, job.ScanProblem);
        Assert.Equal(1, job.Pages);
        Assert.Equal(JobState.Scanning, job.State);
        Assert.Single(kenny.Folders.Pages(job.Id));
    }

    [Fact]
    public async Task Busy_scanner_is_reported_after_the_busy_wait()
    {
        await using var kenny = await new JobHarness(null, null, ("Busy", "true")).StartAsync();

        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync());

        Assert.Equal(ScanProblem.Busy, job.ScanProblem);
    }

    [Fact]
    public async Task Delayed_duplex_publishes_its_first_page_and_keeps_it_when_capture_is_interrupted()
    {
        await using var kenny = await new JobHarness(null, null, ("PageDelayMs", "60000")).StartAsync();
        Assert.Equal(ScannerState.Idle, (await kenny.Client.GetStatusAsync(Ct)).State);
        var id = await kenny.StartJobAsync(JobHarness.Duplex);
        await kenny.Scanner.ReleasePageAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        Job? live;
        do
        {
            live = await kenny.Store.GetAsync(id, Ct);
            if (live?.Pages != 1)
                await Task.Delay(20, Ct);
        } while (live?.Pages != 1 && DateTime.UtcNow < deadline);

        Assert.True(live?.Scanning);
        Assert.Equal(1, live?.Pages);
        Assert.Single(kenny.Folders.CapturedPages(id));

        var other = await kenny.WaitForScanAsync(await kenny.StartJobAsync());
        Assert.Equal(ScanProblem.Busy, other.ScanProblem);
        Assert.Equal(0, other.Pages);

        await kenny.StopAsync();
        var interrupted = await kenny.WaitForScanAsync(id);
        Assert.Equal(JobState.Scanning, interrupted.State);
        Assert.Equal(ScanProblem.Interrupted, interrupted.ScanProblem);
        Assert.Equal(1, interrupted.Pages);
        Assert.Single(kenny.Folders.Pages(id));
        Assert.Equal(ScannerState.Idle, (await kenny.Client.GetStatusAsync(Ct)).State);
    }

    [Fact]
    public async Task Stopped_scanner_is_not_ready()
    {
        await using var kenny = await new JobHarness(null, null, ("State", "Stopped")).StartAsync();

        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync());

        Assert.Equal(ScanProblem.NotReady, job.ScanProblem);
    }

    [Fact]
    public async Task Stalled_page_cancels_the_scanner_job()
    {
        var timings = JobHarness.Fast with { StallTimeout = TimeSpan.FromMilliseconds(200) };
        await using var kenny = await new JobHarness(timings, null, ("PageDelayMs", "60000")).StartAsync();

        var job = await kenny.WaitForScanAsync(await kenny.StartJobAsync());

        Assert.Equal(ScanProblem.PageTimeout, job.ScanProblem);
        Assert.Equal(ScannerState.Idle, (await kenny.Client.GetStatusAsync(Ct)).State);
    }

    [Fact]
    public async Task Cancel_stops_a_running_scan_and_deletes_the_job_folder()
    {
        await using var kenny = await new JobHarness(null, null, ("PageDelayMs", "60000")).StartAsync();
        var id = await kenny.StartJobAsync();
        Assert.Equal(JobCommandResult.ScanRunning, await kenny.Runner.ScanAsync(id, ScanAction.Next, Ct));

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.CancelAsync(id, Ct));

        var job = await kenny.Store.GetAsync(id, Ct);
        Assert.Equal(JobState.Cancelled, job?.State);
        Assert.False(job?.Scanning);
        Assert.False(Directory.Exists(Path.Combine(kenny.Folders.Root, id)));
        Assert.Equal(ScannerState.Idle, (await kenny.Client.GetStatusAsync(Ct)).State);
    }

    [Fact]
    public async Task Finishing_ends_scanning_once()
    {
        await using var kenny = await new JobHarness().StartAsync();
        var id = await kenny.StartJobAsync();
        await kenny.WaitForScanAsync(id);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.FinishScanningAsync(id, Ct));
        Assert.NotEqual(JobState.Scanning, (await kenny.Store.GetAsync(id, Ct))?.State);
        Assert.Equal(JobCommandResult.WrongState, await kenny.Runner.FinishScanningAsync(id, Ct));
        Assert.Equal(JobCommandResult.WrongState, await kenny.Runner.ScanAsync(id, ScanAction.Next, Ct));
    }

    [Theory]
    [InlineData("Other", JobHarness.PageByPage, JobCommandResult.UnknownScanner)]
    [InlineData(JobHarness.ScannerName, "other", JobCommandResult.UnknownPreset)]
    public async Task Unknown_scanner_or_preset_creates_no_job(string scanner, string preset, JobCommandResult expected)
    {
        await using var kenny = await new JobHarness().StartAsync();

        var start = await kenny.Runner.StartAsync("tester", scanner, preset, Ct);

        Assert.Equal(new JobStart(null, expected), start);
        Assert.Empty(await kenny.Store.ListOpenAsync(Ct));
    }

    [Fact]
    public async Task Scan_interrupted_by_a_restart_is_marked_and_keeps_its_pages()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var job = await Seed(kenny, scanning: true, updated: DateTimeOffset.UtcNow.AddDays(-15));
        await kenny.Folders.WritePageAsync(job.Id, 1, [1, 2, 3], "image/jpeg", Ct);
        await File.WriteAllBytesAsync(Path.Combine(kenny.Folders.Root, job.Id, ".tmp-leftover"), [0], Ct);

        await kenny.StartAsync();

        var recovered = await kenny.Store.GetAsync(job.Id, Ct);
        Assert.False(recovered?.Scanning);
        Assert.Equal(ScanProblem.Interrupted, recovered?.ScanProblem);
        Assert.Equal(1, recovered?.Pages);
        Assert.Equal(["page-001.jpg"], Directory.EnumerateFiles(Path.Combine(kenny.Folders.Root, job.Id)).Select(Path.GetFileName));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(kenny.Folders.Pages(job.Id)[0], Ct));
    }

    [Fact]
    public async Task Startup_expires_only_old_empty_jobs_and_cleans_temporary_output()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-15);
        cutoff = cutoff.AddTicks(-(cutoff.Ticks % TimeSpan.TicksPerSecond));
        var old = await Seed(kenny, scanning: true, updated: cutoff, pages: 2);
        var recent = await Seed(kenny, scanning: false, updated: DateTimeOffset.UtcNow.AddDays(-13));
        var captured = await Seed(kenny, scanning: false, updated: cutoff);
        await kenny.Folders.WritePageAsync(captured.Id, 1, [1, 2, 3], "application/pdf", Ct);
        var captureTemp = kenny.Folders.TemporaryFile(captured.Id, ".pdf");
        await File.WriteAllBytesAsync(captureTemp, [0], Ct);
        await kenny.Folders.WriteAsync(old.Id, JobFolders.EnhancedPage(1), [0], Ct);
        var draft = await Seed(kenny, scanning: false, updated: cutoff, state: JobState.Review);
        Assert.Equal(DraftSaveStatus.Saved,
            (await kenny.Drafts.SaveAsync(draft.Id, new ReviewDraft { Title = "Synthetic draft" }, Ct)).Status);

        await kenny.StartAsync();

        Assert.Equal(JobState.Cancelled, (await kenny.Store.GetAsync(old.Id, Ct))?.State);
        Assert.False(Directory.Exists(Path.Combine(kenny.Folders.Root, old.Id)));
        Assert.Equal(JobState.Scanning, (await kenny.Store.GetAsync(recent.Id, Ct))?.State);
        var retained = await kenny.Store.GetAsync(captured.Id, Ct);
        Assert.Equal(JobState.Scanning, retained?.State);
        Assert.Equal(captured.Updated, retained?.Updated);
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(kenny.Folders.Pages(captured.Id)[0], Ct));
        Assert.False(File.Exists(captureTemp));
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(draft.Id, Ct))?.State);
        Assert.Equal("Synthetic draft", (await kenny.Drafts.GetAsync(draft.Id, Ct))?.Title);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.ScanAsync(captured.Id, ScanAction.Next, Ct));
        Assert.Equal(2, (await kenny.WaitForScanAsync(captured.Id)).Pages);
        Assert.Equal(["page-001.pdf", "page-002.jpg"], kenny.Folders.Pages(captured.Id).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Periodic_cleanup_keeps_jammed_and_failed_captures_until_discarded()
    {
        var time = new RetentionTime();
        await using var kenny = await new JobHarness(time, null, o => o.Jobs.RetentionDays = 1, ("JamAfterPage", "1")).StartAsync();
        var jammed = await kenny.WaitForScanAsync(await kenny.StartJobAsync(JobHarness.Duplex));
        Assert.Equal(ScanProblem.PaperJam, jammed.ScanProblem);
        var jammedPage = Assert.Single(kenny.Folders.Pages(jammed.Id));
        var jammedBytes = await File.ReadAllBytesAsync(jammedPage, Ct);

        var failed = await Seed(kenny, scanning: false, updated: time.GetUtcNow());
        await kenny.Folders.WritePageAsync(failed.Id, 1, [1, 2, 3], "application/pdf", Ct);
        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.FinishScanningAsync(failed.Id, Ct));
        Assert.Equal(ProcessingProblem.UnsupportedPageFormat, (await kenny.WaitForProcessingAsync(failed.Id)).ProcessingProblem);
        var empty = await Seed(kenny, scanning: false, updated: time.GetUtcNow());
        var temps = new[] { jammed.Id, failed.Id }.Select(id => kenny.Folders.TemporaryFile(id, ".jpg")).ToArray();
        foreach (var temp in temps)
            await File.WriteAllBytesAsync(temp, [0], Ct);

        time.TickAfter(TimeSpan.FromHours(30));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (temps.Any(File.Exists) || (await kenny.Store.GetAsync(empty.Id, timeout.Token))?.State != JobState.Cancelled)
        {
            await Task.Delay(20, timeout.Token);
            time.TickAfter(TimeSpan.Zero);
        }

        var recovered = await kenny.Store.GetAsync(jammed.Id, Ct);
        Assert.Equal(JobState.Scanning, recovered?.State);
        Assert.Equal(ScanProblem.PaperJam, recovered?.ScanProblem);
        Assert.Equal(jammedBytes, await File.ReadAllBytesAsync(jammedPage, Ct));
        Assert.Equal(JobState.Failed, (await kenny.Store.GetAsync(failed.Id, Ct))?.State);
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(kenny.Folders.Pages(failed.Id)[0], Ct));
        Assert.False(Directory.Exists(Path.Combine(kenny.Folders.Root, empty.Id)));

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.CancelAsync(failed.Id, Ct));
        Assert.Equal(JobState.Cancelled, (await kenny.Store.GetAsync(failed.Id, Ct))?.State);
        Assert.False(Directory.Exists(Path.Combine(kenny.Folders.Root, failed.Id)));
    }

    [Fact]
    public async Task Accept_files_one_document_with_pages_assets_values_reviewer_and_evidence()
    {
        await using var kenny = await new JobHarness(
            configure: options => options.Context.File = JobHarness.ParityContext).StartAsync();
        var id = await kenny.SeedReviewAsync(new ReviewDraft
        {
            Title = "Rechnung Versicherung",
            Date = "2024-03-01",
            Correspondent = "Musterfirma GmbH",
            DocumentType = "Rechnung",
            Tags = { "Versicherung" },
            Fields = { new DraftField { Name = "Rechnungsbetrag", Value = "EUR123.45" } },
            Summary = "Synthetische Rechnung.",
        });
        await kenny.Folders.WriteTextAsync(id, JobFolders.TesseractText,
            "Musterfirma GmbH, Rechnung vom 01.03.2024, Versicherung, 123,45 EUR.", Ct);
        await kenny.Folders.WriteTextAsync(id, JobFolders.TesseractPagesJson,
            """[{"Number":1,"SourcePage":1,"Text":"Musterfirma GmbH, Rechnung vom 01.03.2024, Versicherung, 123,45 EUR."}]""", Ct);
        await kenny.Folders.WriteTextAsync(id, JobFolders.AiReply,
            """{"titel":"Rechnung Musterfirma","datum":"2024-03-01","datumsbeleg":"vom 01.03.2024","korrespondent":"Musterfirma GmbH","partnerbeleg":"Musterfirma GmbH","typ":"Rechnung","typbeleg":"Rechnung","tags":[{"name":"Versicherung","beleg":"Versicherung"}],"felder":[{"name":"Rechnungsbetrag","wert":"EUR123.45","beleg":"123,45 EUR"}],"kurz":"Synthetische Rechnung.","unsicher":"","nicht_vorhanden":[],"entscheidung":""}""", Ct);

        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(id, "erika", Ct));

        var job = await kenny.Store.GetAsync(id, Ct);
        Assert.Equal(JobState.Done, job?.State);
        Assert.Equal("erika", job?.ReviewedBy);
        Assert.NotNull(job?.Reviewed);
        Assert.NotNull(job?.DocumentId);
        var read = Assert.IsType<DocumentDetails>(
            await kenny.Documents.GetAsync(job!.DocumentId!.Value, await kenny.TestUserAsync(), Ct));
        Assert.Equal(job.DocumentId, read.Id);
        Assert.Equal("erika", read.ReviewedBy);
        Assert.Equal(job.Reviewed, read.ReviewedAt);
        Assert.NotNull(read.FiledAt);
        Assert.Equal("Rechnung Versicherung", read.Title);
        Assert.Equal(new DateOnly(2024, 3, 1), read.DocumentDate);
        Assert.Equal("Musterfirma GmbH", read.Correspondent?.Name);
        Assert.Equal("Rechnung", read.Type?.Name);
        Assert.Equal("Versicherung", Assert.Single(read.Tags).Name);
        Assert.Equal(123.45m, Assert.Single(read.Fields).Number);
        Assert.NotEmpty(read.ReviewChecks);
        Assert.Equal([PageTextEngine.Tesseract], Assert.Single(read.Pages).Texts.Select(t => t.Engine).ToArray());
        Assert.Equal(
            [DocumentAssetKind.Original, DocumentAssetKind.ArchivePdf, DocumentAssetKind.Preview],
            read.Assets.Select(a => a.Kind).Order().ToArray());
        Assert.Equal([id], read.JobIds);
        Assert.All(read.Assets, asset => Assert.All(asset.Pages, page => Assert.Equal(Assert.Single(read.Pages).Id, page.PageId)));
        Assert.True(kenny.Folders.Exists(id, JobFolders.DocumentPdf));
        Assert.True(kenny.Folders.Exists(id, JobFolders.TesseractText));
        Assert.True(kenny.Folders.Exists(id, JobFolders.ReviewDraft));
        await using var verify = kenny.Database();
        Assert.Equal(1, await verify.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Accept_is_refused_for_a_job_that_is_not_in_review_or_has_no_draft()
    {
        await using var kenny = await new JobHarness().StartAsync();
        var done = await kenny.SeedReviewAsync(new ReviewDraft { Title = "Testrechnung" });
        await kenny.Runner.AcceptAsync(done, "erika", Ct);
        var withoutDraft = await kenny.SeedReviewAsync(new ReviewDraft { Title = "Testrechnung" });
        kenny.Folders.Remove(withoutDraft, JobFolders.ReviewDraft);
        var scanning = await Seed(kenny, scanning: false, updated: DateTimeOffset.UtcNow);

        Assert.Equal(JobCommandResult.WrongState, await kenny.Runner.AcceptAsync(done, "max", Ct));
        Assert.Equal(JobCommandResult.InvalidDraft, await kenny.Runner.AcceptAsync(withoutDraft, "erika", Ct));
        Assert.Equal(JobCommandResult.WrongState, await kenny.Runner.AcceptAsync(scanning.Id, "erika", Ct));
        Assert.Equal(JobCommandResult.NotFound, await kenny.Runner.AcceptAsync("missing", "erika", Ct));
        Assert.Equal("erika", (await kenny.Store.GetAsync(done, Ct))?.ReviewedBy);
        await using var db = kenny.Database();
        Assert.Equal(1, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Accept_is_refused_when_the_browser_has_a_stale_draft_revision()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var id = await kenny.SeedReviewAsync(new ReviewDraft { Title = "Testrechnung" });
        var stale = await kenny.Drafts.GetAsync(id, Ct);
        var newer = await kenny.Drafts.GetAsync(id, Ct);
        Assert.NotNull(stale);
        Assert.NotNull(newer);
        newer.Title = "Aktualisierte Testrechnung";
        Assert.Equal(DraftSaveStatus.Saved, (await kenny.Drafts.SaveAsync(id, newer, Ct)).Status);

        Assert.Equal(
            JobCommandResult.StaleDraft,
            await kenny.Runner.AcceptAsync(id, "erika", stale.Revision, Ct));
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(id, Ct))?.State);
        Assert.Null((await kenny.Store.GetAsync(id, Ct))?.Reviewed);
    }

    [Fact]
    public async Task Accept_rechecks_validation_on_the_server()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var id = await kenny.SeedReviewAsync(new ReviewDraft { Title = " " });
        var draft = await kenny.Drafts.GetAsync(id, Ct);
        Assert.NotNull(draft);

        Assert.Equal(
            JobCommandResult.InvalidDraft,
            await kenny.Runner.AcceptAsync(id, "erika", draft.Revision, Ct));
        Assert.Equal(JobState.Review, (await kenny.Store.GetAsync(id, Ct))?.State);
    }

    [Fact]
    public async Task Failed_filing_leaves_the_review_recoverable_and_retry_creates_one_document()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var id = await kenny.SeedReviewAsync(new ReviewDraft { Title = "Testrechnung" });
        var draft = await kenny.Drafts.GetAsync(id, Ct);
        Assert.NotNull(draft);
        await File.WriteAllTextAsync(kenny.ArchiveFolder, "not a directory", Ct);

        Assert.Equal(
            JobCommandResult.FilingFailed,
            await kenny.Runner.AcceptAsync(id, "erika", draft.Revision, Ct));
        var failed = await kenny.Store.GetAsync(id, Ct);
        Assert.Equal(JobState.Review, failed?.State);
        Assert.Null(failed?.Reviewed);
        Assert.Null(failed?.DocumentId);
        Assert.NotNull(await kenny.Drafts.GetAsync(id, Ct));
        await using (var verify = kenny.Database())
            Assert.Equal(0, await verify.Documents.CountAsync(Ct));

        File.Delete(kenny.ArchiveFolder);
        Assert.Equal(
            JobCommandResult.Accepted,
            await kenny.Runner.AcceptAsync(id, "erika", draft.Revision, Ct));
        Assert.Equal(JobState.Done, (await kenny.Store.GetAsync(id, Ct))?.State);
        await using var documents = kenny.Database();
        Assert.Equal(1, await documents.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Lost_job_update_recovers_committed_document_without_reopening_source_files()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var id = await kenny.SeedReviewAsync(new ReviewDraft { Title = "Testrechnung" });
        var draft = await kenny.Drafts.GetAsync(id, Ct);
        Assert.NotNull(draft);
        Assert.Equal(JobCommandResult.Accepted, await kenny.Runner.AcceptAsync(id, "erika", Ct));
        var committed = (await kenny.Store.GetAsync(id, Ct))?.DocumentId;
        Assert.NotNull(committed);
        foreach (var file in new[]
        {
            kenny.Folders.Page(id, 1),
            kenny.Folders.File(id, JobFolders.EnhancedPage(1)),
            kenny.Folders.File(id, JobFolders.DocumentPdf),
            kenny.Folders.File(id, JobFolders.PagesJson),
        }.OfType<string>())
            File.Delete(file);
        await kenny.Store.UpdateAsync(id, job =>
        {
            job.State = JobState.Review;
            job.ReviewedBy = null;
            job.Reviewed = null;
            job.DocumentId = null;
        }, Ct);

        Assert.Equal(
            JobCommandResult.Accepted,
            await kenny.Runner.AcceptAsync(id, "max", draft.Revision, Ct));
        var recovered = await kenny.Store.GetAsync(id, Ct);
        Assert.Equal(committed, recovered?.DocumentId);
        Assert.Equal("erika", recovered?.ReviewedBy);
        await using var db = kenny.Database();
        Assert.Equal(1, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Done_job_is_never_deleted_by_retention()
    {
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var job = await Seed(kenny, scanning: false, updated: DateTimeOffset.UtcNow.AddDays(-400));
        await kenny.Store.UpdateAsync(job.Id, j => j.State = JobState.Done, Ct);
        await kenny.Database().Jobs.Where(j => j.Id == job.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.Updated, DateTimeOffset.UtcNow.AddDays(-400)), Ct);

        await kenny.StartAsync();

        Assert.Equal(JobState.Done, (await kenny.Store.GetAsync(job.Id, Ct))?.State);
        Assert.True(Directory.Exists(Path.Combine(kenny.Folders.Root, job.Id)));
        Assert.Equal(JobCommandResult.WrongState, await kenny.Runner.CancelAsync(job.Id, Ct));
    }

    static async Task<Job> Seed(JobHarness kenny, bool scanning, DateTimeOffset updated, int pages = 0, JobState state = JobState.Scanning,
        string preset = JobHarness.PageByPage, ScanMode mode = ScanMode.PageByPage)
    {
        var job = new Job
        {
            Id = JobFolders.NewId(),
            User = "tester",
            Scanner = JobHarness.ScannerName,
            Preset = preset,
            Mode = mode,
            State = state,
            Scanning = scanning,
            Pages = pages,
            Created = updated,
            Updated = updated,
        };
        kenny.Folders.Create(job.Id);
        return await kenny.Store.AddAsync(job, Ct);
    }

    sealed class RetentionTime : TimeProvider
    {
        long _utcTicks = DateTimeOffset.UtcNow.Ticks;
        Action? _tick;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != TimeSpan.FromHours(6))
                return base.CreateTimer(callback, state, dueTime, period);
            _tick = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void TickAfter(TimeSpan elapsed)
        {
            Interlocked.Add(ref _utcTicks, elapsed.Ticks);
            (_tick ?? throw new InvalidOperationException("The retention timer was not started."))();
        }
    }
}
