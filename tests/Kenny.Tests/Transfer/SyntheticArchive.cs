using System.Text;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Ocr;
using Kenny.Core.Paperless;
using Kenny.Core.Research;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace Kenny.Tests.Transfer;

/// <summary>
/// Fills an instance with invented data that uses every table and every column at least once. The round-trip test checks
/// that; a new column needs a value here.
/// </summary>
internal static class SyntheticArchive
{
    public const string OtherUser = "jörg.müller";
    public const string UniqueWord = "Zwiebelkuchenrezept";
    public const string Title = "Rechnung Überlandwerk Größe 日本語 🐕";
    public static readonly Guid Invoice = Guid.Parse("0199a000-0000-7000-8000-000000000001");
    public static readonly Guid Letter = Guid.Parse("0199a000-0000-7000-8000-000000000002");
    public static readonly Guid Trashed = Guid.Parse("0199a000-0000-7000-8000-000000000003");
    public static readonly Guid Bare = Guid.Parse("0199a000-0000-7000-8000-000000000004");
    public const string DoneJob = "0199a000000070008000000000000a01";
    public const string ReviewJob = "0199a000000070008000000000000a02";
    public const string FailedJob = "0199a000000070008000000000000a03";
    public const string DiscardedJob = "0199a000000070008000000000000a04";

    static readonly DateTimeOffset s_time = new(2024, 2, 29, 22, 15, 30, 123, 456, TimeSpan.Zero);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task SeedAsync(TransferInstance instance)
    {
        var other = (await instance.Get<AccountService>().CreateAsync(OtherUser, "Jörg Müller", TransferInstance.Password,
            isAdmin: true, instance.Admin.Id, UiLanguage.German, Ct)).Account!;
        var owner = instance.Admin.Id;
        // The first look at the tags, or the first analysis, adds those of the archive context and remembers it.
        await instance.Get<TagStore>().ListAsync(Ct);
        await using var db = instance.Open();
        await db.Accounts.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastSignIn, s_time).SetProperty(x => x.LastScanner, "Flur")
            .SetProperty(x => x.LastPreset, "simplex").SetProperty(x => x.DailySpendFloorDate, new DateOnly(2024, 2, 29))
            .SetProperty(x => x.Disabled, x => x.Id == other.Id), Ct);

        var correspondent = new Correspondent { Name = "Überlandwerk \"Nord\" & Söhne" };
        var insured = new DocumentTag
        {
            Name = "Haushalt/Straße",
            Rule = "Betrifft den Haushalt",
            Exclusion = "Keine Werbung",
            Reach = TagReach.Mentioned,
            Mode = TagMode.Suggest,
            DefinitionChanged = s_time,
            Subjects = { new() { Position = 0, Name = "Haus", Terms = ["Hauptstraße 1", "Hauptstr."] }, new() { Position = 1, Name = "Garten", Terms = [] } },
        };
        db.AddRange(correspondent, insured);
        await db.SaveChangesAsync(Ct);
        // Gaps in the numbers must survive, because saved filters and corrections refer to them.
        var number = new DocumentField { Name = "Zählerstand", Kind = DocumentFieldKind.WholeNumber };
        var share = new DocumentField { Name = "Anteil", Kind = DocumentFieldKind.Number };
        var paid = new DocumentField { Name = "Erledigt", Kind = DocumentFieldKind.Boolean };
        db.AddRange(number, share, paid);
        await db.SaveChangesAsync(Ct);
        var money = await db.Set<DocumentField>().FirstAsync(f => f.Kind == DocumentFieldKind.Money, Ct);
        var date = await db.Set<DocumentField>().FirstAsync(f => f.Kind == DocumentFieldKind.Date, Ct);
        var text = await db.Set<DocumentField>().FirstAsync(f => f.Kind == DocumentFieldKind.Text, Ct);
        var type = await db.Set<DocumentType>().FirstAsync(t => t.Name == "Rechnung", Ct);

        await SeedJobsAsync(instance, db);
        var original = await StoreAsync(instance, DocumentAssetKind.Original, "synthetic invoice original");
        var pdf = await StoreAsync(instance, DocumentAssetKind.ArchivePdf, "synthetic searchable pdf");
        var preview = await StoreAsync(instance, DocumentAssetKind.Preview, "synthetic preview 1");
        var preview2 = await StoreAsync(instance, DocumentAssetKind.Preview, "synthetic preview 2");

        var invoice = new Document
        {
            Id = Invoice,
            OwnerId = owner,
            Revision = 2,
            HouseholdVisible = true,
            Source = "scan",
            SourceItemId = DoneJob,
            SourcePart = 1,
            FiledAt = s_time,
            ReviewedBy = TransferInstance.AdminName,
            ReviewedAt = s_time.AddMinutes(1),
            Title = Title,
            Summary = "Zusammenfassung mit \"Anführung\", Zeilen-\numbruch und <Klammern>.",
            SourceMetadataJson = """{"Content": "Volltext aus der Quelle", "Nested": {"Größe": [1, 2.50, null]}}""",
            DocumentDate = new DateOnly(2023, 12, 31),
            CorrespondentId = correspondent.Id,
            TypeId = type.Id,
        };
        invoice.Tags.Add(insured);
        invoice.Tags.Add(await db.Set<DocumentTag>().OrderBy(t => t.Id).FirstAsync(Ct));
        invoice.Fields.Add(new() { Field = money, Kind = money.Kind, Number = 1234.50m, Currency = "EUR" });
        invoice.Fields.Add(new() { Field = date, Kind = date.Kind, Date = new DateOnly(2024, 1, 15) });
        invoice.Fields.Add(new() { Field = text, Kind = text.Kind, Text = "K-0815 ä" });
        invoice.Fields.Add(new() { Field = number, Kind = number.Kind, WholeNumber = long.MaxValue });
        invoice.Fields.Add(new() { Field = share, Kind = share.Kind, Number = 0.123456789012345678901234567m });
        invoice.Fields.Add(new() { Field = paid, Kind = paid.Kind, Boolean = true });
        var first = Page(1, 2, "Seite eins: " + UniqueWord + " für Größe XL", "Seite eins aus Mistral");
        var second = Page(2, 1, "Seite zwei 日本語", null);
        invoice.Pages.Add(first);
        invoice.Pages.Add(second);
        invoice.Assets.Add(Asset(5, DocumentAssetKind.Original, original, "application/pdf", (first, 2), (second, 1)));
        invoice.Assets.Add(Asset(6, DocumentAssetKind.ArchivePdf, pdf, "application/pdf", (first, 1), (second, 2)));
        invoice.Assets.Add(Asset(7, DocumentAssetKind.Preview, preview, "image/jpeg", (first, 1)));
        invoice.Assets.Add(Asset(8, DocumentAssetKind.Preview, preview2, "image/jpeg", (second, 1)));
        invoice.Jobs.Add(new() { JobId = DoneJob });
        for (var i = 0; i < 12; i++)
            invoice.ReviewEvidence.Add(new()
            {
                Target = TargetKind.Field,
                TargetName = $"Feld {11 - i}",
                Value = "EUR1234.50",
                Quote = "Gesamtbetrag 1.234,50 €",
                EvidenceGrade = EvidenceGrade.Normalised,
                Grade = ValueGrade.Review,
                Reason = ReviewReason.CheckAmount,
            });
        invoice.Corrections.Add(new()
        {
            Revision = 2,
            ReviewedById = other.Id,
            ReviewedBy = "Jörg Müller",
            ReviewedAt = s_time.AddDays(1),
            BeforeJson = Snapshot("Rechnung", correspondent.Name, money.Id),
            AfterJson = Snapshot(Title, null, money.Id),
        });
        // Same original bytes and another owner: two documents, one file.
        var letter = new Document { Id = Letter, OwnerId = other.Id, Source = "paperless:development", SourceItemId = "17", Title = "Vertraulicher Brief", FiledAt = s_time };
        letter.Pages.Add(Page(1, 1, "Privater Inhalt", null, id: 13));
        letter.Assets.Add(Asset(9, DocumentAssetKind.Original, original, "application/pdf", (letter.Pages[0], 1)));
        var trashed = new Document { Id = Trashed, OwnerId = owner, Source = "pdf", SourceItemId = "x", SourcePart = 3, Title = "Im Papierkorb", TrashedAt = s_time.AddDays(2) };
        trashed.Assets.Add(Asset(10, DocumentAssetKind.Original, await StoreAsync(instance, DocumentAssetKind.Original, "synthetic scan"), "image/tiff"));
        // Only what the schema demands.
        var bare = new Document { Id = Bare, OwnerId = owner, Source = "test", SourceItemId = "bare", Title = "" };
        db.AddRange(invoice, letter, trashed, bare);
        await db.SaveChangesAsync(Ct);

        db.AddRange(
            Embedding(Invoice, null, null, "metadata", 2, 0.25f), Embedding(Invoice, first.Id, PageTextEngine.Tesseract, $"page/{first.Id:N}/Tesseract", 2, -1.5f),
            Embedding(Invoice, first.Id, PageTextEngine.Mistral, $"page/{first.Id:N}/Mistral", 2, 1e-7f), Embedding(Invoice, second.Id, PageTextEngine.Tesseract, $"page/{second.Id:N}/Tesseract", 2, 3f),
            Embedding(Letter, null, null, "metadata", 1, 0.5f), Embedding(Letter, letter.Pages[0].Id, PageTextEngine.Tesseract, $"page/{letter.Pages[0].Id:N}/Tesseract", 1, 0.75f),
            Embedding(Bare, null, null, "metadata", 1, 0.1f));
        db.Add(new DeletedDocumentSource { Id = Id(20), Source = "paperless:development", SourceItemId = "99", SourcePart = 1, DeletedAt = s_time });
        db.Add(new CorrectionRule { Id = Id(21), OwnerId = owner, HouseholdVisible = true, Target = CorrectionRuleTarget.CustomField, TargetName = money.Name, Match = "EUR1", Replacement = "EUR2", Reason = "Tippfehler", CreatedAt = s_time });
        SeedHistory(db, owner);
        db.ResearchWorkspaces.Add(new()
        {
            AccountId = owner,
            Changed = s_time,
            StateJson = $$"""{"filters": {"text": "Größe", "tagIds": [{{insured.Id}}], "documentIds": [], "numericRanges": []}, "selectedIds": ["{{Invoice}}"], "groupBy": "None", "view": "Grid"}""",
        });
        db.Settings.AddRange(
            new() { Key = SettingsStore.GeneralKey, Json = """{"DateFormat": "yyyy-MM-dd", "TimeFormat": "HH:mm", "DailyLimitUsd": 1.25, "RetentionDays": 30, "SessionDays": 7}""", ChangedBy = OtherUser, Changed = s_time },
            new() { Key = SettingsStore.ScannersKey, Json = """{"Revision": "0199a000-0000-7000-8000-0000000000ff", "Scanners": [{"Name": "Flur", "Url": "http://192.0.2.10", "EsclRoot": "/eSCL"}]}""", ChangedBy = OtherUser, Changed = s_time });
        await db.SaveChangesAsync(Ct);
    }

    public const string ScanningJob = "0199a000000070008000000000000b01";
    public const string ProcessingJob = "0199a000000070008000000000000b02";

    /// <summary>A scan and a processing run that the export meets while they are running.</summary>
    public static async Task SeedRunningJobsAsync(TransferInstance instance)
    {
        await using var db = instance.Open();
        db.Jobs.AddRange(
            new Job { Id = ScanningJob, User = "tester", Scanner = "Flur", Preset = "simplex", State = JobState.Scanning, Scanning = true, Created = s_time, Updated = s_time },
            new Job { Id = ProcessingJob, User = "tester", Scanner = "Flur", Preset = "simplex", State = JobState.Processing, Step = ProcessingStep.Tesseract, Pages = 1, Created = s_time, Updated = s_time });
        await db.SaveChangesAsync(Ct);
        instance.Jobs.Create(ScanningJob);
        instance.Jobs.Create(ProcessingJob);
        await instance.Jobs.WritePageAsync(ScanningJob, 1, [1], "image/jpeg", Ct);
        await instance.Jobs.WritePageAsync(ScanningJob, 2, [2], "image/jpeg", Ct);
        await instance.Jobs.WritePageAsync(ProcessingJob, 1, [3], "image/jpeg", Ct);
    }

    static async Task SeedJobsAsync(TransferInstance instance, Kenny.Core.Data.KennyDb db)
    {
        var upload = await StoreAsync(instance, DocumentAssetKind.Original, "synthetic uploaded pdf");
        db.Jobs.AddRange(
            new Job
            {
                Id = DoneJob,
                User = TransferInstance.AdminName,
                Scanner = "Flur",
                Preset = "simplex",
                Mode = ScanMode.Simplex,
                State = JobState.Done,
                Pages = 2,
                BlankPages = 1,
                TextSource = PageTextEngine.Mistral,
                TesseractCharacters = 100,
                TesseractMs = 2000,
                MistralCharacters = 110,
                MistralPages = 2,
                MistralMs = 900,
                PromptVersion = 7,
                ChatPromptTokens = 1200,
                ChatCompletionTokens = 300,
                ChatMs = 4000,
                ReviewedBy = TransferInstance.AdminName,
                Reviewed = s_time,
                DocumentId = Invoice,
                CostMicroUsd = 4200,
                Created = s_time.AddHours(-1),
                Updated = s_time,
            },
            new Job
            {
                Id = ReviewJob,
                User = OtherUser,
                Scanner = "",
                Preset = "",
                Source = JobSource.Pdf,
                State = JobState.Review,
                Pages = 1,
                OriginalFileName = "Müll & Größe (1).pdf",
                OriginalSha256 = upload,
                ExactDuplicate = true,
                MistralProblem = MistralOcrProblem.RateLimited,
                AnalysisProblem = AnalysisProblem.DailyLimit,
                TagProblem = AnalysisProblem.Unreachable,
                Created = s_time,
                Updated = s_time,
            },
            new Job { Id = FailedJob, User = OtherUser, Scanner = "Flur", Preset = "simplex", State = JobState.Failed, ScanProblem = ScanProblem.PaperJam, ProcessingProblem = ProcessingProblem.TesseractFailed, Pages = 1, Created = s_time, Updated = s_time },
            new Job { Id = DiscardedJob, User = OtherUser, Scanner = "Flur", Preset = "simplex", State = JobState.Cancelled, Created = s_time, Updated = s_time });
        await db.SaveChangesAsync(Ct);
        foreach (var id in new[] { DoneJob, ReviewJob, FailedJob })
        {
            instance.Jobs.Create(id);
            await instance.Jobs.WritePageAsync(id, 1, Encoding.UTF8.GetBytes("page of " + id), "image/jpeg", Ct);
        }
        await instance.Jobs.WriteAsync(DoneJob, JobFolders.EnhancedPage(1), [4, 5, 6], Ct);
        await instance.Jobs.WriteTextAsync(DoneJob, JobFolders.TesseractText, "Erkannter Text", Ct);
        await instance.Jobs.WriteTextAsync(ReviewJob, JobFolders.OriginalPdf, "synthetic uploaded pdf", Ct);
        await instance.Jobs.WriteTextAsync(ReviewJob, JobFolders.ReviewDraft, """{"Revision": 3, "Title": "Vom Menschen korrigiert"}""", Ct);
        await instance.Jobs.WriteTextAsync(ReviewJob, JobFolders.AiReply, """{"titel": "Vorschlag"}""", Ct);
    }

    static void SeedHistory(Kenny.Core.Data.KennyDb db, int owner)
    {
        var import = new PaperlessImportJob
        {
            Id = Id(30),
            OwnerId = owner,
            SourceNamespace = "paperless:development",
            PlanSha256 = new string('a', 64),
            Mode = PaperlessImportMode.AiMetadata,
            State = PaperlessImportJobState.Paused,
            ExpectedSourceRows = 9,
            ExpectedDocuments = 3,
            ExpectedOriginalReferences = 3,
            ExpectedDistinctOriginals = 2,
            ExpectedTagAssignments = 4,
            ExpectedFieldValues = 5,
            ExpectedRelationshipReferences = 6,
            Created = s_time,
            Updated = s_time,
            Checkpoints =
            {
                new() { SourceItemId = "17", ExpectedSha256 = new string('b', 64), State = PaperlessImportCheckpointState.Filed, Attempts = 1, DocumentId = Letter, Completed = s_time },
                new() { SourceItemId = "18", ExpectedSha256 = new string('c', 64), State = PaperlessImportCheckpointState.Failed, Attempts = 2, Problem = "original-missing" },
            },
        };
        for (var i = 5; i > 0; i--)
            import.Issues.Add(new() { Origin = PaperlessImportIssueOrigin.DryRun, Kind = PaperlessImportReport.IssueKind.Unsupported, Source = PaperlessImportReport.SourceKind.CustomField, SourceId = i, Field = "data_type", Reason = "unsupported-type", RelatedId = 4, FieldId = 2 });
        var task = new AiTaskRun
        {
            Name = "metadata",
            JobId = DoneJob,
            DocumentId = Invoice,
            Source = "scan",
            SourceItemId = DoneJob,
            SourcePart = 1,
            Provider = "Mistral",
            Model = "synthetic-chat",
            PromptVersion = 7,
            CheckVersion = "4",
            State = AiTaskState.Succeeded,
            Outcome = "accepted",
            Requests = 1,
            PromptTokens = 1200,
            CompletionTokens = 300,
            MicroUsd = 4000,
            Started = s_time,
            Completed = s_time.AddSeconds(4),
            Checks = { new() { Check = "evidence", Target = "Zahlungsbetrag", Decision = "Review", Reason = "CheckAmount" }, new() { Check = "evidence", Target = "Datum", Decision = "TextMatch" } },
        };
        db.AddRange(import, task);
        db.SaveChanges();
        db.Costs.Add(new() { JobId = DoneJob, DocumentId = Invoice, Source = "scan", SourceItemId = DoneJob, SourcePart = 1, TaskRunId = task.Id, Provider = "Mistral", Model = "synthetic-chat", Kind = CostKind.Chat, Time = s_time, Reserved = true, Units = 1500, MicroUsd = 4000 });
        db.MaintenanceSessions.Add(new()
        {
            Id = Id(40),
            OwnerId = owner,
            VisibleDocumentCount = 3,
            State = MaintenanceSessionState.Stopped,
            Created = s_time,
            Updated = s_time,
            Items =
            {
                new()
                {
                    Id = Id(41), SuggestionId = "duplicate-original:1", Kind = MaintenanceSuggestionKind.DuplicateOriginal, Impact = MaintenanceImpact.High, ImpactScore = 90, Rank = 1, DocumentIds = [Invoice, Letter],
                    EvidenceJson = $$$"""[{"kind": "duplicate-original", "data": {"sha256": "{{{new string('d', 64)}}}"}}]""", Decision = MaintenanceSessionDecision.Confirm, State = MaintenanceSessionItemState.Decided,
                    Decided = s_time, StopAfter = true, Problem = "none",
                    Changes = { new() { Id = Id(42), DocumentId = Invoice, Revision = 1, DraftJson = """{"title": "Neuer Titel"}""", State = MaintenanceSessionChangeState.Changed, CorrectionRevision = 2, Completed = s_time } },
                },
            },
        });
    }

    static Task<string> StoreAsync(TransferInstance instance, DocumentAssetKind kind, string content)
    {
        var bytes = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return kind == DocumentAssetKind.Original ? instance.Blobs.StoreOriginalAsync(bytes, Ct) : instance.Blobs.StoreDerivativeAsync(bytes, Ct);
    }

    static DocumentPage Page(int number, int sourceNumber, string tesseract, string? mistral, int id = 10)
    {
        var page = new DocumentPage { Id = Id(id + number), Number = number, SourceNumber = sourceNumber, Texts = { new() { Engine = PageTextEngine.Tesseract, Text = tesseract } } };
        if (mistral is not null)
            page.Texts.Add(new() { Engine = PageTextEngine.Mistral, Text = mistral });
        return page;
    }

    static DocumentAsset Asset(int id, DocumentAssetKind kind, string sha256, string mediaType, params (DocumentPage Page, int Number)[] pages)
    {
        var asset = new DocumentAsset { Id = Id(id), Kind = kind, Sha256 = sha256, MediaType = mediaType };
        foreach (var (page, number) in pages)
            asset.Pages.Add(new() { Page = page, Number = number });
        return asset;
    }

    static DocumentEmbedding Embedding(Guid document, Guid? page, PageTextEngine? engine, string source, int revision, float value) => new()
    {
        DocumentId = document,
        PageId = page,
        Engine = engine,
        SourceId = source,
        Model = TransferInstance.CountingEmbeddings.Model,
        DocumentRevision = revision,
        IndexedAt = s_time,
        Vector = new Vector(Enumerable.Range(0, 1024).Select(i => value + i / 3f).ToArray()),
    };

    static string Snapshot(string title, string? correspondent, int fieldId) =>
        new DocumentMetadataSnapshot(title, "Zusammenfassung", new DateOnly(2023, 12, 31), correspondent, "Rechnung", ["Haushalt/Straße"],
            [new(fieldId, "Zahlungsbetrag", DocumentFieldKind.Money, "EUR1234.50")]).ToJson();

    static Guid Id(int number) => Guid.Parse($"0199a000-0000-7000-8000-{number + 0x1000:x12}");
}
