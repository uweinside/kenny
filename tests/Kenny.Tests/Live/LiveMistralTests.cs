using Kenny.Core;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;
using Kenny.Core.Research;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Data;
using Kenny.Tests.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Live;

/// <summary>
/// Paid requests against the real Mistral API (OCR and chat), on a synthetic page of the fake scanner, synthetic letters and the synthetic example context. They run only with
/// <c>KENNY_LIVE_MISTRAL=1</c> and the key in <c>~/.config/kenny/mistral_key</c>, so a normal test run costs nothing.
/// </summary>
public sealed class LiveMistralTests
{
    const string KeyFile = "~/.config/kenny/mistral_key";
    static readonly System.Text.Json.JsonSerializerOptions Indented = new() { WriteIndented = true };

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Mistral_ocr_and_the_ai_step_work_on_a_synthetic_page()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("KENNY_LIVE_MISTRAL") == "1", "Paid; set KENNY_LIVE_MISTRAL=1 to run.");
        Assert.SkipUnless(File.Exists(HomePath.Expand(KeyFile)), $"No key file at {KeyFile}.");
        Tools.SkipUnlessOcrToolsAreInstalled();
        await using var kenny = await new JobHarness(null, o =>
        {
            o.Ocr.Engine = OcrEngine.Compare;
            o.Ocr.TestDocumentsOnly = true;
            o.Mistral.KeyFile = KeyFile;
            o.Context.File = System.IO.Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json");
        }).StartAsync();

        var job = await kenny.ScanAndProcessAsync();

        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"State {job.State}, text from {job.TextSource}, Mistral problem {job.MistralProblem?.ToString() ?? "none"}");
        output?.WriteLine($"Tesseract: {job.TesseractCharacters} characters in {job.TesseractMs} ms");
        output?.WriteLine($"Mistral: {job.MistralPages} pages, {job.MistralCharacters} characters in {job.MistralMs} ms, {job.CostMicroUsd / 1_000_000m} USD");
        Assert.Equal(JobState.Review, job.State);
        Assert.Null(job.MistralProblem);
        Assert.Equal(Kenny.Core.Documents.PageTextEngine.Mistral, job.TextSource);
        var text = await File.ReadAllTextAsync(kenny.Folders.File(job.Id, JobFolders.MistralText), Ct);
        Assert.Contains("Testdokument", text, StringComparison.Ordinal);
        Assert.Contains("123,45", text, StringComparison.Ordinal);
        Assert.Equal(1, job.MistralPages);

        // The AI step on the same page: counts and field names only, never the reply's content.
        var proposal = await kenny.Processor.ProposalAsync(job.Id, Ct);
        var report = new
        {
            job.AnalysisProblem,
            job.PromptVersion,
            job.ChatPromptTokens,
            job.ChatCompletionTokens,
            ChatSeconds = job.ChatMs / 1000.0,
            CostUsd = job.CostMicroUsd / 1_000_000m,
            proposal?.Review?.Status,
            Filled = proposal?.Review is { } r ? new[] { ("Date", r.Proposed.Date), ("Correspondent", r.Proposed.Correspondent), ("DocumentType", r.Proposed.DocumentType) }
                .Where(v => v.Item2 is not null).Select(v => v.Item1).Concat(r.Proposed.Fields.Select(f => f.Key)).ToList() : [],
            Grades = proposal?.Review?.Checks.GroupBy(c => c.Grade).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            DecisionAsked = !string.IsNullOrWhiteSpace(proposal?.Reply.Decision),
            TitleLength = proposal?.Reply.Title.Length,
        };
        if (Environment.GetEnvironmentVariable("KENNY_LIVE_REPORT") is { Length: > 0 } file)
            await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(report, Indented), Ct);
        Assert.Null(job.AnalysisProblem);
        Assert.NotNull(proposal);
    }

    [Fact]
    public async Task Mistral_embeddings_feed_hybrid_search_and_ask_kenny_on_synthetic_documents()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("KENNY_LIVE_MISTRAL") == "1", "Paid; set KENNY_LIVE_MISTRAL=1 to run.");
        Assert.SkipUnless(File.Exists(HomePath.Expand(KeyFile)), $"No key file at {KeyFile}.");
        using var database = PostgresFixture.Instance.CreateDatabase();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new MistralTimings());
        services.AddOptions<KennyOptions>().Configure(o =>
        {
            o.Mistral.KeyFile = KeyFile;
            o.Mistral.DailyLimitUsd = 1m;
        });
        services.AddSingleton(database.Connection);
        services.AddKennyCore();
        await using var provider = services.BuildServiceProvider();

        await using var db = database.CreateDbContext();
        var account = new Account
        {
            Username = "owner",
            NormalizedUsername = "OWNER",
            DisplayName = "owner",
            SecurityStamp = Guid.NewGuid().ToString("N"),
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        var caller = new SignedInUser(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);
        var energy = AddDocument(account, "Solar yield report", "energy",
            "The photovoltaic modules on the south roof produced 4,200 kWh in 2026.");
        db.Documents.AddRange(energy,
            AddDocument(account, "Dental invoice", "dentist", "Crown on tooth 26, invoice total 845.20 EUR."),
            AddDocument(account, "Car insurance", "car", "Annual premium for the compact car: 512.40 EUR."));
        await db.SaveChangesAsync(Ct);
        const string question = "How much electricity did the solar panels generate?";

        var warmer = provider.GetRequiredService<DocumentEmbeddingWarmer>();
        var index = provider.GetRequiredService<DocumentEmbeddingIndex>();
        var indexed = await warmer.SweepAsync(Ct);
        var vectors = await db.DocumentEmbeddings.CountAsync(Ct);
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"Indexed {indexed} documents, {vectors} vectors, {(await index.PendingAsync(10, Ct)).Count} pending");
        Assert.Equal(3, indexed);
        Assert.Equal(6, vectors);
        Assert.Empty(await index.PendingAsync(10, Ct));

        var request = new DocumentSearchRequest { Text = question };
        var classic = await new DocumentSearch(database).SearchAsync(request, caller, Ct);
        var hybrid = await provider.GetRequiredService<DocumentSearch>().SearchAsync(request, caller, Ct);
        output?.WriteLine($"Classic hits {classic.Count}, hybrid hits {hybrid.Count}");
        Assert.DoesNotContain(classic, hit => hit.DocumentId == energy.Id);
        Assert.Equal(energy.Id, hybrid[0].DocumentId);

        var answer = await provider.GetRequiredService<AskKenny>().AskAsync(
            new(Guid.NewGuid(), question, new(), []), caller, Ct);
        output?.WriteLine($"Ask Kenny: {answer.Status}, {answer.Claims.Count} claims, {answer.Claims.Sum(c => c.Citations.Count)} citations");
        Assert.Equal(ResearchAnswerStatus.Answered, answer.Status);
        Assert.All(answer.Claims.SelectMany(c => c.Citations), c => Assert.Equal(energy.Id, c.DocumentId));
        Assert.NotEmpty(answer.Claims);
        var cost = await db.Costs.SumAsync(c => c.MicroUsd, Ct);
        output?.WriteLine($"Cost {cost / 1_000_000m} USD");
    }

    static Document AddDocument(Account owner, string title, string item, string text)
    {
        var document = new Document { OwnerId = owner.Id, Source = "synthetic", SourceItemId = item, Title = title };
        var page = new DocumentPage { Number = 1, SourceNumber = 1 };
        page.Texts.Add(new() { Engine = PageTextEngine.Embedded, Text = text });
        document.Pages.Add(page);
        return document;
    }

    // Letters as households get them, all invented. Expected tags must be proposed; optional ones are a matter of taste;
    // anything else is wrong. The names are those of the English default tags.
    static readonly (string Name, string Text, string[] Expected, string[] Optional)[] Letters =
    [
        ("dentist", "Zahnarztpraxis Dr. Beispiel\nRechnung Nr. 2026-118 vom 04.03.2026\nPatientin: Erika Muster\nBehandlung: Krone Zahn 26, Material- und Laborkosten\nRechnungsbetrag: 845,20 EUR\nBitte überweisen Sie auf IBAN DE00 0000 0000 0000 0000 00.",
            ["Health"], ["Taxes"]),
        ("car insurance", "Muster Versicherung AG\nKfz-Versicherung, Vertrag K-4711\nBeitragsrechnung 2026 vom 02.01.2026\nFahrzeug: Kleinwagen, Kennzeichen XX-YY 123\nHaftpflicht und Teilkasko, Jahresbeitrag 512,40 EUR",
            ["Insurance", "Vehicles"], ["Taxes"]),
        ("service charges", "Hausverwaltung Beispiel GmbH\nNebenkostenabrechnung für das Jahr 2025\nMieterin: Erika Muster, Musterweg 5\nHeizung 640,00 EUR, Wasser 210,00 EUR, Hausmeister 95,00 EUR, Müllabfuhr 120,00 EUR\nNachzahlung: 65,00 EUR",
            ["Home"], ["Taxes", "Energy & utilities"]),
        ("electricity", "Stadtwerke Musterstadt\nJahresabrechnung Strom 2025, Kundennummer 99887\nZählerstand alt 10.200 kWh, neu 12.750 kWh\nVerbrauch 2.550 kWh, Betrag 892,50 EUR\nNeuer Abschlag: 75,00 EUR monatlich",
            ["Energy & utilities"], []),
        ("heating repair", "Heizungsbau Muster\nRechnung vom 11.02.2026\nWartung der Gasheizung und Austausch der Umwälzpumpe, Musterweg 5\nArbeitslohn 280,00 EUR, Material 190,00 EUR, zzgl. 19 % MwSt.\nHinweis: Der Lohnanteil kann nach § 35a EStG geltend gemacht werden.",
            ["Repairs & maintenance", "Taxes"], ["Home"]),
        ("payslip", "Beispiel Maschinenbau GmbH\nEntgeltabrechnung Januar 2026\nMitarbeiter: Max Muster, Personalnummer 4711\nBruttogehalt 3.900,00 EUR, Lohnsteuer 520,00 EUR, Rentenversicherung 362,70 EUR, Pflegeversicherung 70,20 EUR\nAuszahlungsbetrag 2.540,10 EUR",
            ["Work"], ["Taxes"]),
        ("groceries", "Supermarkt Muster\nKassenbon 14.03.2026\nMilch 1,19\nBrot 2,89\nÄpfel 3,45\nSumme EUR 7,53\nenthaltene MwSt. 7 % 0,49\nEC-Karte",
            [], []),
        ("laptop", "Technikmarkt Beispiel\nRechnung 7788 vom 20.01.2026\n1 Notebook 14 Zoll, Seriennummer SN-0000, 899,00 EUR\nGarantie: 24 Monate ab Kaufdatum\nBezahlt mit Kreditkarte",
            ["Purchases & warranties"], ["Taxes"]),
        ("kindergarten", "Stadt Musterstadt, Jugendamt\nBescheid über den Kita-Beitrag vom 01.08.2025\nKind: Lina Muster, Kita Regenbogen\nMonatlicher Elternbeitrag: 180,00 EUR\nGegen diesen Bescheid kann innerhalb eines Monats Widerspruch erhoben werden.",
            ["Family & children"], ["Authorities", "Taxes"]),
        ("vet", "Tierarztpraxis Beispiel\nRechnung vom 09.02.2026\nTier: Hund Bello\nImpfung und Untersuchung, 86,40 EUR",
            ["Pets"], []),
        ("donation", "Hilfswerk Beispiel e. V.\nBestätigung über Geldzuwendungen im Sinne des § 10b EStG\nZuwendender: Max Muster\nBetrag: 120,00 EUR, Tag der Zuwendung: 05.12.2025\nEs handelt sich nicht um den Verzicht auf Erstattung von Aufwendungen.",
            ["Donations", "Taxes"], []),
        ("pension", "Deutsche Rentenversicherung\nRenteninformation 2026\nVersicherte: Erika Muster\nIhre künftige Regelaltersrente beträgt nach heutigem Stand 1.480,00 EUR monatlich.",
            ["Pension & retirement"], []),
        ("English phone bill", "Example Mobile Ltd\nYour monthly bill, 3 March 2026\nCustomer: Erika Muster\nMobile plan 10 GB: 15.00 EUR\nWe will collect the amount by direct debit from your bank account.",
            ["Internet & phone"], []),
        ("care level", "Pflegekasse Muster\nBescheid vom 12.01.2026\nFür Otto Muster wird Pflegegrad 3 anerkannt. Das Pflegegeld beträgt 599,00 EUR monatlich.\nRechtsbehelfsbelehrung: Gegen diesen Bescheid kann Widerspruch erhoben werden.",
            ["Care"], ["Insurance"]),
    ];

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_default_tags_sort_synthetic_household_letters(string language)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("KENNY_LIVE_MISTRAL") == "1", "Paid; set KENNY_LIVE_MISTRAL=1 to run.");
        Assert.SkipUnless(File.Exists(HomePath.Expand(KeyFile)), $"No key file at {KeyFile}.");
        await using var kenny = new JobHarness(null, o =>
        {
            o.Mistral.KeyFile = KeyFile;
            o.Mistral.DailyLimitUsd = 1;
            o.Context.File = System.IO.Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json");
        });
        await kenny.PrepareAsync();
        await kenny.Accounts.CreateAsync("erika", null, "lange-passphrase-1", isAdmin: true, actorId: null, language, Ct);
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        var english = DefaultTags.For("en").Zip(DefaultTags.For(language)).ToDictionary(pair => pair.Second.Name, pair => pair.First.Name);
        var lines = new System.Collections.Concurrent.ConcurrentBag<string>();
        int missed = 0, wrong = 0, failed = 0;
        var cost = 0m;

        await Parallel.ForEachAsync(Letters, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = Ct }, async (letter, token) =>
        {
            var proposal = new ModelReply(letter.Text.Split('\n')[0], null, "", null, "", null, "", [], [], "", "", "", []);
            var result = await kenny.GetRequired<TagAnalyzer>().AnalyseAsync(JobFolders.NewId(), letter.Text, proposal, token);
            var yes = result.ReplyJson is { } json
                ? TaggingReply.Read(json).Verdicts.Where(v => v.Kind == TaggingVerdictKind.Yes).Select(v => english[v.Candidate]).ToList() : [];
            var missing = letter.Expected.Except(yes).ToList();
            var extra = yes.Except(letter.Expected).Except(letter.Optional).ToList();
            Interlocked.Add(ref missed, missing.Count);
            Interlocked.Add(ref wrong, extra.Count);
            if (result.ReplyJson is null)
                Interlocked.Increment(ref failed);
            lock (lines)
                cost += result.CostUsd;
            lines.Add($"{letter.Name}: yes [{string.Join(", ", yes)}], missing [{string.Join(", ", missing)}], wrong [{string.Join(", ", extra)}], "
                + $"problem {result.Problem?.ToString() ?? "none"}, {result.Requests} requests, {result.Usage.CompletionTokens} tokens, {result.CostUsd} USD");
        });

        lines.Add($"{language}: {missed} missing, {wrong} wrong, {failed} failed, {cost} USD");
        var report = string.Join('\n', lines.Order(StringComparer.Ordinal));
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        if (Environment.GetEnvironmentVariable("KENNY_LIVE_REPORT") is { Length: > 0 } file)
            await File.WriteAllTextAsync($"{file}.{language}", report, Ct);
        // The model varies from run to run, so a single slip is no failure.
        Assert.True(failed == 0 && missed + wrong <= 2, report);
    }
}
