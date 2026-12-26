using System.Text.Json;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Imaging;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;
using Kenny.FakeScanner;
using Kenny.Tests.Ocr;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Kenny.Tests.Jobs;

public sealed class JobProcessingTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static JobHarness Compare(MistralMock mistral, decimal dailyLimit = 5m, params (string, string)[] scanner) =>
        new(null, o =>
        {
            o.Ocr.Engine = OcrEngine.Compare;
            o.Ocr.TestDocumentsOnly = true;
            o.Mistral.Url = mistral.Url;
            o.Mistral.DailyLimitUsd = dailyLimit;
            o.Context.File = JobHarness.ParityContext;
        }, scanner);

    [Fact]
    public async Task Tesseract_only_produces_the_pdf_and_text_for_review()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        await using var kenny = await new JobHarness().StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        Assert.Equal(JobState.Review, job.State);
        Assert.Equal(PageTextEngine.Tesseract, job.TextSource);
        Assert.Null(job.MistralProblem);
        Assert.True(kenny.Folders.Exists(job.Id, JobFolders.DocumentPdf));
        Assert.True(kenny.Folders.Exists(job.Id, JobFolders.EnhancedPage(1)));
        var text = await File.ReadAllTextAsync(kenny.Folders.File(job.Id, JobFolders.TesseractText), Ct);
        Assert.Contains("Testdokument", text, StringComparison.Ordinal);
        Assert.Equal(text.Length, job.TesseractCharacters);
        Assert.Equal(0, job.CostMicroUsd);
    }

    [Fact]
    public async Task Compare_feeds_mistral_text_to_the_ai_and_records_the_cost()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock().Ocr(200, MistralMock.Answer("# Synthetisches Testdokument"));
        await using var kenny = await Compare(mistral).StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        Assert.Equal(JobState.Review, job.State);
        Assert.Equal(PageTextEngine.Mistral, job.TextSource);
        Assert.Equal(1, job.MistralPages);
        Assert.Equal(4000, job.CostMicroUsd);
        Assert.Equal("# Synthetisches Testdokument", await File.ReadAllTextAsync(kenny.Folders.File(job.Id, JobFolders.MistralText), Ct));
        Assert.Equal(0.004m, (await kenny.Spending.SummaryAsync(Ct)).TodayUsd);
    }

    [Fact]
    public async Task Metadata_proposal_is_stored_with_its_prompt_version_and_cost()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock()
            .Ocr(200, MistralMock.Answer("# Synthetisches Testdokument"))
            .Chat(
                (200, MistralMock.ChatAnswer(MistralMock.ValidReply)),
                (200, MistralMock.ChatAnswer(TagReply())));
        await using var kenny = await Compare(mistral).StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        Assert.True(job.State == JobState.Review, job.ProcessingProblem?.ToString() ?? job.State.ToString());
        Assert.Null(job.AnalysisProblem);
        Assert.Equal(Kenny.Core.Ai.MetadataPrompt.Version, job.PromptVersion);
        Assert.Equal((2000, 1000), (job.ChatPromptTokens, job.ChatCompletionTokens));
        Assert.Equal(4000 + 3500, job.CostMicroUsd);
        var reply = await File.ReadAllTextAsync(kenny.Folders.File(job.Id, JobFolders.AiReply), Ct);
        Assert.Contains("Rechnung Musterfirma", reply, StringComparison.Ordinal);
        Assert.True(kenny.Folders.Exists(job.Id, JobFolders.AiTagReply));
        // The AI read Mistral's text.
        var user = mistral.ChatRequests[0].RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        Assert.Contains("# Synthetisches Testdokument", user, StringComparison.Ordinal);
    }

    static string TagReply() => """
        {"tags":[
          {"name":"Versicherung","tag":"Versicherung","urteil":"nein","grund":"Nicht belegt.","beleg":""},
          {"name":"Fahrzeug","tag":"Fahrzeug","urteil":"nein","grund":"Nicht belegt.","beleg":""},
          {"name":"Nachlass","tag":"Nachlass","urteil":"nein","grund":"Nicht belegt.","beleg":""},
          {"name":"Rechnung","tag":"Rechnung","urteil":"ja","grund":"Rechnung.","beleg":"# Synthetisches Testdokument"},
          {"name":"Urkunde","tag":"Urkunde","urteil":"nein","grund":"Nicht belegt.","beleg":""},
          {"name":"Nebenkosten JJJJ","tag":"Nebenkosten 2024","urteil":"nein","grund":"Nicht belegt.","beleg":""}
        ]}
        """;

    [Fact]
    public async Task Failing_analysis_still_reaches_the_review()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock().Ocr(200, MistralMock.Answer("Text")).Chat((401, "{}"));
        await using var kenny = await Compare(mistral).StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        Assert.Equal(JobState.Review, job.State);
        Assert.Equal(Kenny.Core.Ai.AnalysisProblem.Unauthorized, job.AnalysisProblem);
        Assert.False(kenny.Folders.Exists(job.Id, JobFolders.AiReply));
    }

    [Fact]
    public async Task Failing_mistral_falls_back_to_tesseract()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock().Ocr(500);
        await using var kenny = await Compare(mistral).StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        Assert.Equal(JobState.Review, job.State);
        Assert.Equal(PageTextEngine.Tesseract, job.TextSource);
        Assert.Equal(MistralOcrProblem.ServerError, job.MistralProblem);
        Assert.Equal(0, job.CostMicroUsd);
    }

    [Fact]
    public async Task Daily_limit_skips_mistral_without_a_request()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock().Ocr(200, MistralMock.Answer("Text"));
        await using var kenny = await Compare(mistral, dailyLimit: 0.003m).StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        Assert.Equal(MistralOcrProblem.DailyLimit, job.MistralProblem);
        Assert.Equal(PageTextEngine.Tesseract, job.TextSource);
        Assert.Equal(0, mistral.OcrRequests);
    }

    [Theory]
    [InlineData(JobHarness.Simplex, 2)]
    [InlineData(JobHarness.Duplex, 4)]
    public async Task Feeder_job_becomes_one_pdf_of_all_scanned_sides(string preset, int expectedPages)
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        await using var kenny = await new JobHarness(null, null, ("PagesInFeeder", "2")).StartAsync();

        var job = await kenny.ScanAndProcessAsync(preset);

        Assert.Equal(JobState.Review, job.State);
        var pages = await kenny.Processor.PagesAsync(job.Id, Ct);
        Assert.Equal(expectedPages, pages?.Count);
        Assert.Equal(0, job.BlankPages);
    }

    [Fact]
    public async Task Another_duplex_document_is_saved_while_the_first_is_waiting_for_analysis()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock().Ocr(200, MistralMock.Answer("Synthetic OCR"));
        mistral.Server.Given(Request.Create().WithPath("/v1/chat/completions").UsingPost())
            .RespondWith(Response.Create().WithDelay(TimeSpan.FromSeconds(20)).WithStatusCode(200)
                .WithBody(MistralMock.ChatAnswer(MistralMock.ValidReply)));
        await using var kenny = await Compare(mistral, scanner: [("PagesInFeeder", "1")]).StartAsync();
        var first = await kenny.StartJobAsync(JobHarness.Duplex);
        var deadline = DateTime.UtcNow.AddSeconds(25);
        Job? analysing;
        do
        {
            analysing = await kenny.Store.GetAsync(first, Ct);
            if (analysing?.Step != ProcessingStep.Analysing)
                await Task.Delay(50, Ct);
        } while (analysing?.Step != ProcessingStep.Analysing && DateTime.UtcNow < deadline);
        Assert.Equal(ProcessingStep.Analysing, analysing?.Step);

        var next = await kenny.WaitForScanAsync(await kenny.StartJobAsync(JobHarness.Duplex));

        Assert.Equal(2, kenny.Folders.Pages(next.Id).Count);
        Assert.Equal(JobState.Processing, next.State);
        Assert.Equal(ProcessingStep.Waiting, next.Step);
        Assert.Equal(JobState.Processing, (await kenny.Store.GetAsync(first, Ct))?.State);
    }

    [Fact]
    public async Task Omitted_blanks_keep_source_references_for_both_ocr_engines()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        using var mistral = new MistralMock().Ocr(200, MistralMock.Answer("First source", "Third source"));
        await using var kenny = new JobHarness(null, o =>
        {
            o.Ocr.Engine = OcrEngine.Compare;
            o.Ocr.TestDocumentsOnly = true;
            o.Mistral.Url = mistral.Url;
            o.Context.File = JobHarness.ParityContext;
        });
        await kenny.PrepareAsync();
        var id = JobFolders.NewId();
        kenny.Folders.Create(id);
        await kenny.Folders.WritePageAsync(id, 1, FakePages.Jpeg(1, 300, "RGB24"), "image/jpeg", Ct);
        await kenny.Folders.WritePageAsync(id, 2, FakePages.Jpeg(2, 300, "RGB24"), "image/jpeg", Ct);
        await kenny.Folders.WritePageAsync(id, 3, FakePages.Jpeg(3, 300, "RGB24"), "image/jpeg", Ct);
        var first = new EnhancedPage(1, 0, false, 0.02, false);
        var blank = new EnhancedPage(2, 0, false, 0.0001, true);
        var third = new EnhancedPage(3, 0, false, 0.02, false);
        var pages = PageMappings.Identify([first, blank, third], kenny.Folders.Pages(id));
        await kenny.Folders.WriteAsync(id, JobFolders.PagesJson, JsonSerializer.SerializeToUtf8Bytes(pages), Ct);
        await kenny.Folders.WriteAsync(id, JobFolders.EnhancedPage(1), FakePages.Jpeg(1, 300, "RGB24"), Ct);
        await kenny.Folders.WriteAsync(id, JobFolders.EnhancedPage(3), FakePages.Jpeg(3, 300, "RGB24"), Ct);
        await kenny.Store.AddAsync(new Job
        {
            Id = id,
            User = "tester",
            Scanner = JobHarness.ScannerName,
            Preset = JobHarness.PageByPage,
            State = JobState.Processing,
            Pages = 3,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        }, Ct);

        await kenny.StartAsync();
        var job = await kenny.WaitForProcessingAsync(id);

        Assert.Equal(JobState.Review, job.State);
        var manifest = await kenny.Processor.PagesAsync(id, Ct);
        Assert.Equal([1, null, 2], manifest?.Select(page => page.OcrPage));
        var tesseract = await kenny.Processor.OcrPagesAsync(id, OcrEngine.Tesseract, Ct);
        var mistralPages = await kenny.Processor.OcrPagesAsync(id, OcrEngine.Mistral, Ct);
        Assert.Equal([1, 3], tesseract?.Select(page => page.SourcePage));
        Assert.Equal([1, 3], mistralPages?.Select(page => page.SourcePage));
        Assert.Equal(["First source", "Third source"], mistralPages?.Select(page => page.Text));
        Assert.True(kenny.Folders.Exists(id, JobFolders.TesseractPagesJson));
        Assert.True(kenny.Folders.Exists(id, JobFolders.MistralPagesJson));
    }

    [Fact]
    public async Task Processing_interrupted_by_a_restart_resumes()
    {
        Tools.SkipUnlessOcrToolsAreInstalled();
        await using var kenny = new JobHarness();
        await kenny.PrepareAsync();
        var job = new Job
        {
            Id = JobFolders.NewId(),
            User = "tester",
            Scanner = JobHarness.ScannerName,
            Preset = JobHarness.PageByPage,
            State = JobState.Processing,
            Step = ProcessingStep.Tesseract,
            Pages = 1,
            Created = DateTimeOffset.UtcNow,
            Updated = DateTimeOffset.UtcNow,
        };
        kenny.Folders.Create(job.Id);
        await kenny.Folders.WritePageAsync(job.Id, 1, Kenny.FakeScanner.FakePages.Jpeg(1, 300, "RGB24"), "image/jpeg", Ct);
        await kenny.Store.AddAsync(job, Ct);

        await kenny.StartAsync();

        Assert.Equal(JobState.Review, (await kenny.WaitForProcessingAsync(job.Id)).State);
    }
}
