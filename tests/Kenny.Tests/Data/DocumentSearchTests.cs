using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Data;

public sealed class DocumentSearchTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Finds_German_and_English_stems_and_cites_the_best_page()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var document = NewDocument(owner, "Firmenpost", "letter");
        var german = AddPage(document, "Die Versicherungen gelten ab Dezember.", PageTextEngine.Tesseract);
        var english = AddPage(document, "The runners were running across the bridge.", PageTextEngine.Embedded);
        // A second engine's match must not produce another result for the document.
        german.Texts.Add(new() { Engine = PageTextEngine.Mistral, Text = german.Texts[0].Text });
        db.Documents.Add(document);
        await db.SaveChangesAsync(Ct);
        var search = new DocumentSearch(database);

        var de = Assert.Single(await search.SearchAsync(new() { Text = "Versicherung" }, Session(owner), Ct));
        Assert.Equal(document.Id, de.DocumentId);
        AssertPassage(de, german, "Versicherungen");
        var en = Assert.Single(await search.SearchAsync(new() { Text = "run bridge" }, Session(owner), Ct));
        AssertPassage(en, english, "running", "bridge");
    }

    [Fact]
    public async Task Highlights_literal_partial_and_fuzzy_matches_without_interpreting_source_markup()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var document = NewDocument(owner, "Synthetic letter", "letter");
        var page = AddPage(document, "\u0001<script>sample</script>\u0002 Versicherungsnummer A100%_testz");
        db.Documents.Add(document);
        db.Documents.Add(NewDocument(owner, "A100xXtestz", "wildcard-decoy"));
        await db.SaveChangesAsync(Ct);
        var search = new DocumentSearch(database);

        var partial = Assert.Single(await search.SearchAsync(new() { Text = "sicherungsnum" }, Session(owner), Ct));
        AssertPassage(partial, page, "sicherungsnum");
        Assert.Contains(Assert.IsType<DocumentSearchHit.Passage>(partial.Match).Spans,
            s => !s.Highlighted && s.Text.Contains("<script>", StringComparison.Ordinal));
        var fuzzy = Assert.Single(await search.SearchAsync(new() { Text = "Versicherungsnummre" }, Session(owner), Ct));
        AssertPassage(fuzzy, page, "Versicherungsnummer");
        var literal = Assert.Single(await search.SearchAsync(new() { Text = "100%_test" }, Session(owner), Ct));
        AssertPassage(literal, page, "100%_test");
    }

    [Fact]
    public async Task Relevance_prefers_summary_full_text_then_literal_substring_then_fuzzy()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var fuzzy = NewDocument(owner, "Calibratoin", "fuzzy", 1);
        var partial = NewDocument(owner, "Microcalibrationkit", "partial", 2);
        var stemmed = NewDocument(owner, "Instrument", "summary", 3);
        stemmed.Summary = "Calibrations were recorded.";
        db.Documents.AddRange(fuzzy, partial, stemmed);
        await db.SaveChangesAsync(Ct);

        var hits = await new DocumentSearch(database).SearchAsync(new() { Text = "calibration" }, Session(owner), Ct);
        Assert.Equal(new[] { stemmed.Id, partial.Id, fuzzy.Id }, hits.Select(hit => hit.DocumentId));
        AssertPassage(hits[0], null, "Calibrations");
    }

    [Fact]
    public async Task Combines_label_date_and_typed_ranges_and_sorts_ties_across_pages()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var count = new DocumentField { Name = "Anzahl", Kind = DocumentFieldKind.WholeNumber };
        var decimalField = new DocumentField { Name = "Messwert", Kind = DocumentFieldKind.Number };
        var money = new DocumentField { Name = "Betrag", Kind = DocumentFieldKind.Money };
        var mainTag = new DocumentTag { Name = "Beleg" };
        var extraTag = new DocumentTag { Name = "Geprüft" };
        var correspondent = new Correspondent { Name = "Testverein" };
        var type = new DocumentType { Name = "Quittung" };
        var date = new DateOnly(2026, 1, 2);

        Document Example(string part, int id, DateOnly? day, string currency = "EUR",
            decimal amount = 12.5m, bool bothTags = true, long quantity = 9_007_199_254_740_993, decimal measure = 2.75m)
        {
            var doc = NewDocument(owner, "Example " + part, part, id);
            doc.DocumentDate = day;
            doc.Type = type;
            doc.Correspondent = correspondent;
            doc.Tags.Add(mainTag);
            if (bothTags)
                doc.Tags.Add(extraTag);
            doc.Fields.Add(new() { Field = count, Kind = count.Kind, WholeNumber = quantity });
            doc.Fields.Add(new() { Field = decimalField, Kind = decimalField.Kind, Number = measure });
            doc.Fields.Add(new() { Field = money, Kind = money.Kind, Number = amount, Currency = currency });
            return doc;
        }

        var first = Example("a", 1, date);
        var second = Example("b", 2, date, amount: 13);
        var undated = Example("c", 3, null);
        var older = Example("d", 4, date.AddDays(-1));
        db.Documents.AddRange(second, first, undated, older,
            Example("e", 5, date, "USD"), Example("f", 6, date, amount: 11), Example("g", 7, date, bothTags: false),
            Example("h", 8, date, quantity: 9_007_199_254_740_992), Example("i", 9, date, measure: 2.74m));
        await db.SaveChangesAsync(Ct);
        var search = new DocumentSearch(database);
        var criteria = new DocumentSearchRequest
        {
            Text = "example",
            CorrespondentId = correspondent.Id,
            TypeId = type.Id,
            TagIds = [mainTag.Id, extraTag.Id],
            FromDate = date,
            ThroughDate = date,
            Sort = DocumentSearchSort.Newest,
            Limit = 1,
            NumericRanges =
            [
                new(count.Id, 9_007_199_254_740_992.5m, 9_007_199_254_740_993),
                new(decimalField.Id, 2.75m, null),
                new(money.Id, 12.5m, 13, "EUR"),
            ],
        };

        var result = Assert.Single(await search.SearchAsync(criteria, Session(owner), Ct));
        Assert.Equal(first.Id, result.DocumentId);
        AssertPassage(result, null, "Example");
        Assert.Equal(second.Id, Assert.Single(await search.SearchAsync(criteria with { Offset = 1 }, Session(owner), Ct)).DocumentId);
        Assert.Empty(await search.SearchAsync(criteria with { Offset = 2 }, Session(owner), Ct));
        Assert.Empty(await search.SearchAsync(criteria with { CorrespondentId = correspondent.Id + 1 }, Session(owner), Ct));
        Assert.Empty(await search.SearchAsync(criteria with { TypeId = type.Id + 1 }, Session(owner), Ct));

        var filtered = criteria with { Text = null, FromDate = null, ThroughDate = null, Limit = 10 };
        var newest = await search.SearchAsync(filtered, Session(owner), Ct);
        Assert.Equal(new[] { first.Id, second.Id, older.Id, undated.Id }, newest.Select(hit => hit.DocumentId));
        Assert.All(newest, hit => Assert.Null(hit.Match));
        var oldest = await search.SearchAsync(filtered with { Sort = DocumentSearchSort.Oldest }, Session(owner), Ct);
        Assert.Equal(new[] { older.Id, first.Id, second.Id, undated.Id }, oldest.Select(hit => hit.DocumentId));
        var title = await search.SearchAsync(filtered with { Sort = DocumentSearchSort.Title }, Session(owner), Ct);
        Assert.Equal(new[] { first.Id, second.Id, undated.Id, older.Id }, title.Select(hit => hit.DocumentId));
    }

    [Fact]
    public async Task Search_requires_a_current_session_and_never_grants_admin_access_to_private_matches()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var admin = await AddAccountAsync(db, "admin", admin: true);
        var privateDocument = NewDocument(owner, "Private", "private");
        AddPage(privateDocument, "Synthetic confidential passage");
        var sharedDocument = NewDocument(owner, "Shared", "shared");
        sharedDocument.HouseholdVisible = true;
        AddPage(sharedDocument, "Synthetic household passage");
        db.Documents.AddRange(privateDocument, sharedDocument);
        await db.SaveChangesAsync(Ct);
        var search = new DocumentSearch(database);
        var request = new DocumentSearchRequest { Text = "synthetic" };
        var adminSession = Session(admin);

        Assert.Empty(await search.SearchAsync(request, null, Ct));
        Assert.Empty(await search.SearchAsync(new() { Text = "confidential" }, adminSession, Ct));
        Assert.Equal(2, (await search.SearchAsync(request, Session(owner), Ct)).Count);
        var sharedHit = Assert.Single(await search.SearchAsync(request, adminSession, Ct));
        Assert.Equal(sharedDocument.Id, sharedHit.DocumentId);
        AssertPassage(sharedHit, sharedDocument.Pages[0], "Synthetic");
        Assert.Equal(sharedDocument.Id, Assert.Single(await search.SearchAsync(new(), adminSession, Ct)).DocumentId);
        Assert.Empty(await search.SearchAsync(request, adminSession with { SecurityStamp = "stale" }, Ct));

        sharedDocument.HouseholdVisible = false;
        await db.SaveChangesAsync(Ct);
        Assert.Empty(await search.SearchAsync(request, adminSession, Ct));

        sharedDocument.HouseholdVisible = true;
        admin.Disabled = true;
        await db.SaveChangesAsync(Ct);
        Assert.Empty(await search.SearchAsync(request, adminSession, Ct));
    }

    [Fact]
    public async Task Migration_backfills_existing_rows_and_updates_and_reindex_keep_results_consistent()
    {
        using var database = PostgresFixture.Instance.CreateDatabase(empty: true);
        await using var db = database.CreateDbContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261220094447_AddArchiveDocuments", Ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO accounts (id, username, normalized_username, display_name, security_stamp, password_hash,
                is_admin, disabled, created, changed)
            VALUES (99, 'owner', 'OWNER', 'Owner', 'synthetic', '', false, false, now(), now());
            INSERT INTO documents (id, owner_id, source, source_item_id, source_part, title, summary, household_visible)
            VALUES ('00000000-0000-0000-0000-000000000001', 99, 'test', 'sample', 1, 'Vorläufig', '', false);
            INSERT INTO document_pages (id, document_id, number, source_number)
            VALUES ('00000000-0000-0000-0000-000000000002', '00000000-0000-0000-0000-000000000001', 1, 1);
            INSERT INTO document_page_texts (page_id, engine, text)
            VALUES ('00000000-0000-0000-0000-000000000002', 'Embedded', 'Calibration checks');
            """, Ct);
        await migrator.MigrateAsync(cancellationToken: Ct);
        var search = new DocumentSearch(database);
        var session = new SignedInUser(99, "owner", "Owner", false, "synthetic");

        async Task<IReadOnlyList<DocumentSearchHit>> FindAsync(string term) => await search.SearchAsync(new() { Text = term }, session, Ct);
        Assert.Single(await FindAsync("Vorläufig"));
        Assert.Single(await FindAsync("calibration"));
        await db.Documents.ExecuteUpdateAsync(d => d.SetProperty(p => p.Title, "Umbau"), Ct);
        await db.Set<DocumentPageText>().ExecuteUpdateAsync(t => t.SetProperty(p => p.Text, "Synthetic servicing"), Ct);
        Assert.Empty(await FindAsync("Vorläufig"));
        Assert.Empty(await FindAsync("calibration"));
        Assert.Single(await FindAsync("Umbau"));
        var before = Assert.Single(await FindAsync("service"));

        await db.Database.ExecuteSqlRawAsync("REINDEX TABLE CONCURRENTLY documents", Ct);
        await db.Database.ExecuteSqlRawAsync("REINDEX TABLE CONCURRENTLY document_page_texts", Ct);
        var after = Assert.Single(await FindAsync("service"));
        Assert.Equal(before.DocumentId, after.DocumentId);
        Assert.Equal(before.Match?.PageId, after.Match?.PageId);
        Assert.Equal(before.Match?.Spans.ToArray(), after.Match?.Spans.ToArray());

        await db.Set<DocumentPage>().ExecuteDeleteAsync(Ct);
        Assert.Empty(await FindAsync("service"));
        await db.Documents.ExecuteDeleteAsync(Ct);
        Assert.Empty(await FindAsync("Umbau"));
    }

    [Fact]
    public async Task Candidate_query_can_use_GIN_indexes_for_both_languages_and_trigram_operators()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off; SET LOCAL enable_indexscan = off;", Ct);
        await using var command = DocumentSearch.Matches(db, "Versicherungsnummer").CreateDbCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = "EXPLAIN (COSTS OFF) " + command.CommandText;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var plan = new List<string>();
        while (await reader.ReadAsync(Ct))
            plan.Add(reader.GetString(0));
        var explanation = string.Join('\n', plan);
        TestContext.Current.TestOutputHelper?.WriteLine(explanation);
        foreach (var table in new[] { "documents", "document_page_texts" })
        {
            foreach (var suffix in new[] { "english", "german", "trgm" })
                Assert.Contains($"Bitmap Index Scan on ix_{table}_search_{suffix}", explanation, StringComparison.Ordinal);
        }
        Assert.Contains("~~*", explanation, StringComparison.Ordinal);
        Assert.Contains("%>>", explanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hybrid_search_adds_the_known_semantic_answer_that_classic_search_misses()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var answer = NewDocument(owner, "Synthetic energy evidence", "energy");
        var page = AddPage(answer, "Photovoltaic modules were recorded on the south elevation.");
        var classic = NewDocument(owner, "Rooftop module warranty", "classic");
        db.Documents.AddRange(answer, classic);
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var generator = new SyntheticEmbeddingGenerator();
        var tasks = new AiTaskEmbeddings(
            generator, new Spending(database, options,
                new FixedTime(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))), options);
        var index = new DocumentEmbeddingIndex(database, tasks, TimeProvider.System);
        Assert.Equal(2, await index.IndexAsync(answer.Id, Session(owner), Ct));
        var request = new DocumentSearchRequest { Text = "rooftop module warranty" };

        var classicOnly = Assert.Single(await new DocumentSearch(database).SearchAsync(request, Session(owner), Ct));
        Assert.Equal(classic.Id, classicOnly.DocumentId);
        var hybrid = await new DocumentSearch(database, tasks).SearchAsync(request, Session(owner), Ct);

        Assert.Equal(new[] { answer.Id, classic.Id }.Order().ToArray(),
            hybrid.Select(hit => hit.DocumentId).Order().ToArray());
        var semantic = hybrid.Single(hit => hit.DocumentId == answer.Id);
        AssertPassage(semantic, page);
        Assert.False(Assert.IsType<DocumentSearchHit.Passage>(semantic.Match).Spans.Single().Highlighted);
    }

    [Fact]
    public async Task Embedding_warmer_indexes_new_and_corrected_documents_but_not_trashed_ones()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var filed = NewDocument(owner, "Synthetic energy evidence", "warm-filed");
        AddPage(filed, "Photovoltaic modules were recorded on the south elevation.");
        var trashed = NewDocument(owner, "Synthetic trash", "warm-trashed");
        trashed.TrashedAt = DateTimeOffset.UtcNow;
        db.Documents.AddRange(filed, trashed);
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var tasks = new AiTaskEmbeddings(
            new SyntheticEmbeddingGenerator(), new Spending(database, options, TimeProvider.System), options);
        var index = new DocumentEmbeddingIndex(database, tasks, TimeProvider.System);
        var warmer = new DocumentEmbeddingWarmer(index, TimeProvider.System, new(), NullLogger<DocumentEmbeddingWarmer>.Instance);
        Assert.Equal(filed.Id, Assert.Single(await index.PendingAsync(10, Ct)));

        Assert.Equal(1, await warmer.SweepAsync(Ct));
        Assert.Empty(await index.PendingAsync(10, Ct));
        Assert.Equal(2, await db.DocumentEmbeddings.CountAsync(e => e.DocumentId == filed.Id, Ct));
        Assert.Equal(0, await warmer.SweepAsync(Ct));

        await db.Documents.Where(d => d.Id == filed.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Revision, d => d.Revision + 1), Ct);
        Assert.Equal(filed.Id, Assert.Single(await index.PendingAsync(10, Ct)));
        Assert.Equal(1, await warmer.SweepAsync(Ct));
        Assert.Empty(await index.PendingAsync(10, Ct));
        Assert.Equal(2, await db.DocumentEmbeddings.CountAsync(e => e.DocumentId == filed.Id, Ct));
    }

    [Fact]
    public async Task Embedding_warmer_stops_quietly_while_the_provider_is_unavailable()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        db.Documents.AddRange(NewDocument(owner, "First", "unavailable-1"), NewDocument(owner, "Second", "unavailable-2"));
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var generator = new SyntheticEmbeddingGenerator(false);
        var tasks = new AiTaskEmbeddings(generator, new Spending(database, options, TimeProvider.System), options);
        var index = new DocumentEmbeddingIndex(database, tasks, TimeProvider.System);
        var warmer = new DocumentEmbeddingWarmer(index, TimeProvider.System, new(), NullLogger<DocumentEmbeddingWarmer>.Instance);

        Assert.Equal(0, await warmer.SweepAsync(Ct));

        Assert.Equal(1, generator.Calls);
        Assert.Equal(2, (await index.PendingAsync(10, Ct)).Count);
        Assert.Empty(await db.DocumentEmbeddings.ToListAsync(Ct));
    }

    [Fact]
    public async Task Rejected_documents_do_not_fill_the_pending_batch_and_retry_with_growing_delays()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        for (var id = 1; id <= 26; id++)
            db.Documents.Add(NewDocument(owner, "Rejected", $"rejected-{id}", id));
        db.Documents.Add(NewDocument(owner, "Accepted", "accepted", 27));
        await db.SaveChangesAsync(Ct);
        var clock = new FixedTime(DateTimeOffset.UnixEpoch);
        var generator = new SyntheticEmbeddingGenerator(reject: values => values[0].StartsWith("Rejected", StringComparison.Ordinal));
        var (_, warmer) = EmbeddingServices(database, generator, clock);

        Assert.Equal(1, await warmer.SweepAsync(Ct));
        Assert.Equal(27, generator.Calls);
        db.Documents.Add(NewDocument(owner, "Accepted", "accepted-later", 28));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, await warmer.SweepAsync(Ct));
        Assert.Equal(28, generator.Calls);

        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(0, await warmer.SweepAsync(Ct));
        Assert.Equal(54, generator.Calls);
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(0, await warmer.SweepAsync(Ct));
        Assert.Equal(54, generator.Calls);
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(0, await warmer.SweepAsync(Ct));
        Assert.Equal(80, generator.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Long_documents_use_bounded_requests_and_only_write_vectors_when_all_succeed(bool rejectLast)
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var document = NewDocument(owner, "Synthetic", "large");
        var prefix = new string('a', 15_999);
        AddPage(document, prefix + "\U0001F600tail");
        AddPage(document, new string('b', 8_000));
        AddPage(document, new string('c', 8_000));
        db.Documents.Add(document);
        await db.SaveChangesAsync(Ct);
        var requests = new List<string[]>();
        var generator = new SyntheticEmbeddingGenerator(reject: values =>
        {
            requests.Add(values);
            return rejectLast && requests.Count == 3;
        });
        var (index, _) = EmbeddingServices(database, generator, TimeProvider.System);

        Assert.Equal(rejectLast ? 0 : 4, await index.IndexAsync(document.Id, Session(owner), Ct));
        Assert.Equal(3, requests.Count);
        Assert.All(requests, batch => Assert.InRange(batch.Sum(input => input.Length), 1, 16_000));
        Assert.Contains(prefix, requests.SelectMany(batch => batch));
        Assert.Equal(rejectLast ? 0 : 4, await db.DocumentEmbeddings.CountAsync(Ct));
    }

    [Fact]
    public async Task Whitespace_only_page_text_is_not_embedded_or_left_pending()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var document = NewDocument(owner, "Synthetic", "blank");
        AddPage(document, " \t\r\n\u0085\u00a0\u2003");
        AddPage(document, "Synthetic evidence");
        db.Documents.Add(document);
        await db.SaveChangesAsync(Ct);
        var (index, warmer) = EmbeddingServices(database, new SyntheticEmbeddingGenerator(), TimeProvider.System);

        Assert.Equal(1, await warmer.SweepAsync(Ct));
        Assert.Equal(2, await db.DocumentEmbeddings.CountAsync(Ct));
        Assert.Empty(await index.PendingAsync(10, Ct));
    }

    [Fact]
    public async Task Warmer_skips_documents_trashed_during_a_sweep_and_continues()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var first = NewDocument(owner, "First", "first", 1);
        var second = NewDocument(owner, "Second", "second", 2);
        var third = NewDocument(owner, "Third", "third", 3);
        db.Documents.AddRange(first, second, third);
        await db.SaveChangesAsync(Ct);
        var clock = new FixedTime(DateTimeOffset.UnixEpoch);
        var generator = new SyntheticEmbeddingGenerator(reject: values =>
        {
            if (values[0].StartsWith("First", StringComparison.Ordinal))
                db.Documents.Where(d => d.Id == first.Id || d.Id == second.Id)
                    .ExecuteUpdate(set => set.SetProperty(d => d.TrashedAt, clock.Now));
            return false;
        });
        var (_, warmer) = EmbeddingServices(database, generator, clock);

        Assert.Equal(1, await warmer.SweepAsync(Ct));
        Assert.Equal(2, generator.Calls);
        Assert.Equal(third.Id, Assert.Single(await db.DocumentEmbeddings.ToListAsync(Ct)).DocumentId);
    }

    [Fact]
    public async Task Semantic_search_hides_a_trashed_document_until_it_is_restored()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var storage = new TempFolder();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var caller = Session(owner);
        var document = NewDocument(owner, "Synthetic energy evidence", "trash-semantic");
        AddPage(document, "Photovoltaic modules were recorded on the south elevation.");
        var other = NewDocument(owner, "Synthetic energy evidence", "other-semantic");
        AddPage(other, "Photovoltaic panels were recorded on the north elevation.");
        db.Documents.AddRange(document, other);
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var generator = new SyntheticEmbeddingGenerator();
        var tasks = new AiTaskEmbeddings(generator, new Spending(database, options, TimeProvider.System), options);
        var index = new DocumentEmbeddingIndex(database, tasks, TimeProvider.System);
        Assert.Equal(2, await index.IndexAsync(document.Id, caller, Ct));
        Assert.Equal(2, await index.IndexAsync(other.Id, caller, Ct));
        var search = new DocumentSearch(database, tasks);
        var request = new DocumentSearchRequest { Text = "rooftop module" };
        Assert.Empty(await new DocumentSearch(database).SearchAsync(request, caller, Ct));
        Assert.Equal(2, (await search.SearchAsync(request, caller, Ct)).Count);

        var workspace = new ResearchWorkspaceService(database, search,
            new ArchiveBlobStore(Path.Combine(storage.Path, "archive")), TimeProvider.System);
        await workspace.SaveAsync(new() { SelectedIds = [document.Id] }, caller, Ct);
        var deletion = new DocumentDeletionService(database, TimeProvider.System);
        DocumentMutationSelection[] expected = [new(document.Id, document.Revision)];
        Assert.Equal(DocumentDeletionStatus.Succeeded, (await deletion.MoveSelectionToTrashAsync(expected, caller, Ct)).Status);

        Assert.Equal(other.Id, Assert.Single(await search.SearchAsync(request, caller, Ct)).DocumentId);
        Assert.Equal(DocumentDeletionStatus.Succeeded, (await deletion.RestoreAsync(expected, caller, Ct)).Status);
        Assert.Contains(await search.SearchAsync(request, caller, Ct), hit => hit.DocumentId == document.Id);
    }

    [Fact]
    public async Task Hybrid_search_applies_selection_and_document_access_before_similarity_ranking()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var admin = await AddAccountAsync(db, "admin", admin: true);
        var privateDocument = NewDocument(owner, "Synthetic private solar", "private");
        var sharedDocument = NewDocument(owner, "Synthetic shared solar", "shared");
        sharedDocument.HouseholdVisible = true;
        AddPage(privateDocument, "Photovoltaic coverage 17");
        AddPage(sharedDocument, "Photovoltaic coverage 18");
        db.Documents.AddRange(privateDocument, sharedDocument);
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var generator = new SyntheticEmbeddingGenerator();
        var tasks = new AiTaskEmbeddings(
            generator, new Spending(database, options, TimeProvider.System), options);
        var index = new DocumentEmbeddingIndex(database, tasks, TimeProvider.System);
        await index.IndexAsync(privateDocument.Id, Session(owner), Ct);
        await index.IndexAsync(sharedDocument.Id, Session(owner), Ct);
        var search = new DocumentSearch(database, tasks);
        var request = new DocumentSearchRequest { Text = "rooftop module", DocumentIds = [privateDocument.Id, sharedDocument.Id] };

        var adminHit = Assert.Single(await search.SearchAsync(request, Session(admin), Ct));
        Assert.Equal(sharedDocument.Id, adminHit.DocumentId);
        var selected = Assert.Single(await search.SearchAsync(
            request with { DocumentIds = [privateDocument.Id] }, Session(owner), Ct));
        Assert.Equal(privateDocument.Id, selected.DocumentId);
        Assert.Empty(await search.SearchAsync(
            request with { DocumentIds = [privateDocument.Id] }, Session(admin), Ct));
        Assert.Empty(await search.SearchAsync(request, Session(admin) with { SecurityStamp = "stale" }, Ct));
    }

    [Fact]
    public async Task Search_uses_classic_results_without_calling_a_generator_when_embeddings_are_missing()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var document = NewDocument(owner, "Calibration record", "classic-only");
        db.Documents.Add(document);
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var generator = new SyntheticEmbeddingGenerator();
        var tasks = new AiTaskEmbeddings(
            generator, new Spending(database, options, TimeProvider.System), options);
        var search = new DocumentSearch(database, tasks);

        var hit = Assert.Single(await search.SearchAsync(new() { Text = "calibration" }, Session(owner), Ct));
        Assert.Equal(document.Id, hit.DocumentId);
        Assert.Equal(0, generator.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_keeps_classic_results_when_an_existing_embedding_cannot_generate_a_query_vector(bool rejected)
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = await AddAccountAsync(db, "owner");
        var document = NewDocument(owner, "Synthetic calibration record", "fallback");
        db.Documents.Add(document);
        db.DocumentEmbeddings.Add(new DocumentEmbedding
        {
            DocumentId = document.Id,
            SourceId = "metadata",
            Model = new MistralOptions().EmbeddingModel,
            DocumentRevision = document.Revision,
            Vector = SyntheticEmbeddingGenerator.Vector("calibration"),
            IndexedAt = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero),
        });
        await db.SaveChangesAsync(Ct);
        var options = new Monitor();
        var unavailable = new SyntheticEmbeddingGenerator(available: false, reject: _ => rejected);
        var tasks = new AiTaskEmbeddings(
            unavailable, new Spending(database, options, TimeProvider.System), options);

        var hit = Assert.Single(await new DocumentSearch(database, tasks)
            .SearchAsync(new() { Text = "calibration" }, Session(owner), Ct));
        Assert.Equal(document.Id, hit.DocumentId);
        Assert.Equal(1, unavailable.Calls);
    }

    static (DocumentEmbeddingIndex, DocumentEmbeddingWarmer) EmbeddingServices(
        TestDatabase database, IEmbeddingGenerator<string, Embedding<float>> generator, TimeProvider clock)
    {
        var options = new Monitor();
        var tasks = new AiTaskEmbeddings(generator, new Spending(database, options, clock), options);
        var index = new DocumentEmbeddingIndex(database, tasks, clock);
        return (index, new DocumentEmbeddingWarmer(index, clock, new(), NullLogger<DocumentEmbeddingWarmer>.Instance));
    }

    static async Task<Account> AddAccountAsync(KennyDb db, string name, bool admin = false)
    {
        var account = new Account
        {
            Username = name,
            NormalizedUsername = name.ToUpperInvariant(),
            DisplayName = name,
            IsAdmin = admin,
            SecurityStamp = Guid.NewGuid().ToString("N"),
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account;
    }

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);

    static Document NewDocument(Account owner, string title, string sourceItemId, int? id = null) =>
        new()
        {
            Id = id is int number ? new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)number) : Guid.NewGuid(),
            OwnerId = owner.Id,
            Source = "synthetic",
            SourceItemId = sourceItemId,
            Title = title
        };

    static DocumentPage AddPage(Document doc, string text, PageTextEngine engine = PageTextEngine.Embedded)
    {
        var number = doc.Pages.Count + 1;
        var page = new DocumentPage { Number = number, SourceNumber = number };
        page.Texts.Add(new() { Text = text, Engine = engine });
        doc.Pages.Add(page);
        return page;
    }

    static void AssertPassage(DocumentSearchHit hit, DocumentPage? page, params string[] highlights)
    {
        var passage = Assert.IsType<DocumentSearchHit.Passage>(hit.Match);
        Assert.Equal(page?.Id, passage.PageId);
        Assert.Equal(page?.Number, passage.PageNumber);
        Assert.Equal(highlights, passage.Spans.Where(s => s.Highlighted).Select(s => s.Text));
    }

    sealed class Monitor(KennyOptions? value = null) : IOptionsMonitor<KennyOptions>
    {
        readonly KennyOptions _value = value ?? new KennyOptions();
        public KennyOptions CurrentValue => _value;
        public KennyOptions Get(string? name) => _value;
        public IDisposable? OnChange(Action<KennyOptions, string?> listener) => null;
    }

    sealed class SyntheticEmbeddingGenerator(bool available = true, Func<string[], bool>? reject = null)
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        public int Calls { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(values);
            Calls++;
            var input = values.ToArray();
            if (reject?.Invoke(input) == true)
                return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[1])]));
            return Task.FromResult(available
                ? new GeneratedEmbeddings<Embedding<float>>(input.Select(value =>
                    new Embedding<float>(Vector(value).ToArray()) { ModelId = options?.ModelId }))
                : new GeneratedEmbeddings<Embedding<float>>());
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            if (serviceType == typeof(EmbeddingGeneratorMetadata))
                return new EmbeddingGeneratorMetadata("synthetic", null, "mistral-embed", 1024);
            return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        }

        public void Dispose() { }

        public static Pgvector.Vector Vector(string text)
        {
            var values = new float[1024];
            values[ContainsAny(text, "photovoltaic", "rooftop module") ? 0
                : ContainsAny(text, "calibration", "service") ? 1 : 2] = 1;
            return new Pgvector.Vector(values);
        }

        static bool ContainsAny(string text, params string[] terms) =>
            terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}
