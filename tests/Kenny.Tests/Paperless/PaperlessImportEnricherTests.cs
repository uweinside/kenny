using System.Security.Cryptography;
using Kenny.Core.Configuration;
using Kenny.Core.Ocr;
using Kenny.Core.Paperless;
using Kenny.FakeScanner;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Paperless;

public sealed class PaperlessImportEnricherTests : IDisposable
{
    const string Ocr = "Musterfirma GmbH, Beispielstraße 1\nRechnung Nr. 2024-118 vom 01.03.2024\nGesamtbetrag: 123,45 EUR";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    readonly TempFolder _folder = new();
    readonly MistralMock _mistral = new();

    [Fact]
    public async Task Kenny_ocr_and_metadata_are_reused_as_private_file_ready_outputs()
    {
        Assert.SkipUnless(Tools.Has("pdfinfo") && Tools.Has("pdftoppm") && Tools.Has(OcrMyPdf.Tool),
            "Needs Poppler and ocrmypdf.");
        await using var kenny = new JobHarness(null, options =>
        {
            options.Context.File = JobHarness.ParityContext;
            options.Jobs.Folder = Path.Combine(_folder.Path, "jobs");
            options.Mistral.Url = _mistral.Url;
            options.Ocr.Engine = OcrEngine.Compare;
        });
        await kenny.PrepareAsync();
        var owner = await kenny.TestUserAsync();
        var aiReply = MistralMock.ValidReply.Replace(
            "\"tags\":[]", "\"tags\":[{\"name\":\"AI proposed tag\",\"beleg\":\"Musterfirma\"}]", StringComparison.Ordinal);
        _mistral.Ocr(200, MistralMock.Answer(Ocr)).Chat((200, MistralMock.ChatAnswer(aiReply)));
        var page = Path.Combine(_folder.Path, "page.jpg");
        await File.WriteAllBytesAsync(page, FakePages.Jpeg(1, 75, "RGB24"), Ct);
        var pdf = Path.Combine(_folder.Path, "original.pdf");
        OcrMyPdf.BuildImagePdf([page], pdf);
        var bytes = await File.ReadAllBytesAsync(pdf, Ct);
        using var paperless = new FakePaperless();
        var sourceDocument = paperless.AddDocument("Old Paperless title");
        sourceDocument.Original = bytes;
        var tag = paperless.AddLabel(paperless.Tags, "Paperless retained tag");
        sourceDocument.Tags.Add(tag.Id);
        var plan = PaperlessImportDryRun.Map(paperless.Export(), "paperless:synthetic-enricher");
        var entry = Assert.Single(plan.Documents);
        var job = new PaperlessImportJob
        {
            OwnerId = owner.Id,
            SourceNamespace = plan.Documents[0].Source.Namespace,
            PlanSha256 = "synthetic",
            Mode = PaperlessImportMode.AiMetadata,
            State = PaperlessImportJobState.Running,
            Created = TimeProvider.System.GetUtcNow(),
            Updated = TimeProvider.System.GetUtcNow(),
        };
        var enricher = kenny.GetRequired<IPaperlessImportEnricher>();
        await using var originalContent = new MemoryStream(bytes, writable: false);
        var original = new PaperlessImportOriginal("application/pdf", originalContent);
        var result = await enricher.EnrichAsync(job, entry, original, Ct);
        try
        {
            Assert.Null(result.Problem);
            Assert.Equal("Rechnung Musterfirma 2024-03", result.Title);
            Assert.Equal("Rechnung der Musterfirma über 123,45 EUR.", result.Summary);
            Assert.Equal(new DateOnly(2024, 3, 1), result.Date);
            Assert.Equal("Musterfirma GmbH", result.Correspondent);
            Assert.Equal("Rechnung", result.DocumentType);
            Assert.Equal(1, _mistral.OcrRequests);
            Assert.Single(_mistral.ChatRequests);
            Assert.Contains(result.Pages, p => p.Texts.Any(t => t.Engine == Kenny.Core.Documents.PageTextEngine.Mistral));
            Assert.NotNull(result.ArchivePdf);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), entry.OriginalSha256);
            await using var db = kenny.Database();
            var ocrCost = Assert.Single(await db.Costs
                .Where(cost => cost.Kind == Kenny.Core.Ai.CostKind.Ocr).ToListAsync(Ct));
            Assert.Equal(entry.Source.Namespace, ocrCost.Source);
            Assert.Equal(entry.Source.ItemId, ocrCost.SourceItemId);
            Assert.Equal(entry.Source.Part, ocrCost.SourcePart);
        }
        finally
        {
            await result.DisposeAsync();
            enricher.Complete(entry);
        }
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_folder.Path, "jobs")));
    }

    public void Dispose()
    {
        _mistral.Dispose();
        _folder.Dispose();
    }
}
