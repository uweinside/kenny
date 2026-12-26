using System.Text.Json.Nodes;
using Kenny.Core.Documents;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Data;
using Kenny.Tests.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Kenny.Tests.Tags;

public sealed class TagStoreTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The user imported the rules of the context; the tags in PostgreSQL are the definitions.
    static async Task<JobHarness> KennyAsync()
    {
        var kenny = new JobHarness(null, o => o.Context.File = JobHarness.ParityContext);
        await kenny.PrepareAsync();
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        await kenny.GetRequired<TagStore>().ImportContextRulesAsync(Ct);
        return kenny;
    }

    [Fact]
    public async Task A_saved_definition_is_stored_cleaned_and_reaches_the_metadata_request()
    {
        await using var kenny = await KennyAsync();
        var tags = kenny.GetRequired<TagStore>();

        var saved = await tags.SaveAsync(new TagDraft(null, null, new TagDefinition(" Familie  Muster ")
        {
            Rule = "Alles, was Familie Muster\nbetrifft.",
            Reach = TagReach.Mentioned,
            Subjects =
            [
                new TagSubject("Erika Muster", ["E. Muster", " ", "Musterweg 5", "E. Muster"]),
                new TagSubject("", []),
            ],
        }), Ct);

        Assert.True(saved.Saved);
        var definition = Assert.Single(await tags.ListAsync(Ct), tag => tag.Id == saved.Id).Definition;
        Assert.Equal("Familie Muster", definition.Name);
        Assert.Equal("Alles, was Familie Muster betrifft.", definition.Rule);
        Assert.Equal(["E. Muster", "Musterweg 5"], Assert.Single(definition.Subjects).Terms);
        var entry = (await tags.CatalogAsync(Ct)).PromptJson()["Familie Muster"];
        Assert.Equal(["E. Muster", "Musterweg 5"], entry!["betrifft"]!["Erika Muster"]!.AsArray().Select(term => (string?)term));
        Assert.Contains("im Dokument vorkommt", (string?)entry["reichweite"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_edit_replaces_the_definition_and_a_stale_form_is_refused()
    {
        await using var kenny = await KennyAsync();
        var tags = kenny.GetRequired<TagStore>();
        var created = await tags.SaveAsync(new TagDraft(null, null, new TagDefinition("Haus")
        {
            Rule = "Alles zum Haus.",
            Subjects = [new TagSubject("Musterweg", ["Musterweg 5"]), new TagSubject("Garage", ["Stellplatz 12"])],
        }), Ct);
        var loaded = Assert.Single(await tags.ListAsync(Ct), tag => tag.Id == created.Id);

        var edited = await tags.SaveAsync(new TagDraft(loaded.Id, loaded.Snapshot, new TagDefinition("Haus Musterweg")
        {
            Rule = "Alles zum Haus im Musterweg.",
            Mode = TagMode.Suggest,
            Subjects = [new TagSubject("Garage", ["Stellplatz 12", "Tor 3"])],
        }), Ct);
        var stale = await tags.SaveAsync(new TagDraft(loaded.Id, loaded.Snapshot, new TagDefinition("Haus") { Rule = "Veraltet." }), Ct);

        Assert.True(edited.Saved);
        Assert.Equal(TagProblem.Changed, stale.Problem);
        var definition = Assert.Single(await tags.ListAsync(Ct), tag => tag.Id == created.Id).Definition;
        Assert.Equal(("Haus Musterweg", "Alles zum Haus im Musterweg.", TagMode.Suggest), (definition.Name, definition.Rule, definition.Mode));
        Assert.Equal(["Stellplatz 12", "Tor 3"], Assert.Single(definition.Subjects).Terms);
    }

    [Fact]
    public async Task An_invalid_definition_or_a_taken_name_leaves_the_tags_unchanged()
    {
        await using var kenny = await KennyAsync();
        var tags = kenny.GetRequired<TagStore>();
        var before = (await tags.ListAsync(Ct)).Select(tag => tag.Snapshot).ToList();
        (TagDefinition Definition, TagProblem Problem)[] cases =
        [
            (new TagDefinition(" "), TagProblem.NameMissing),
            (new TagDefinition(new string('x', TagStore.MaxNameLength + 1)), TagProblem.NameTooLong),
            (new TagDefinition("Versicherung") { Rule = "Schon aus dem Kontext importiert." }, TagProblem.NameTaken),
            (new TagDefinition("Neu") { Rule = new string('x', TagStore.MaxRuleLength + 1) }, TagProblem.RuleTooLong),
            (new TagDefinition("Neu") { Subjects = [new TagSubject("", ["Musterweg 5"])] }, TagProblem.SubjectInvalid),
            (new TagDefinition("Neu") { Subjects = [new TagSubject("Erika", []), new TagSubject("Erika", [])] }, TagProblem.SubjectInvalid),
        ];

        foreach (var (definition, problem) in cases)
            Assert.Equal(problem, (await tags.SaveAsync(new TagDraft(null, null, definition), Ct)).Problem);

        Assert.Equal(before, (await tags.ListAsync(Ct)).Select(tag => tag.Snapshot));
    }

    [Fact]
    public async Task A_status_tag_is_manual_however_it_was_created()
    {
        await using var kenny = await KennyAsync();
        var tags = kenny.GetRequired<TagStore>();
        await using (var db = kenny.Database())
        {
            // As a review creates a tag somebody typed.
            db.Add(new DocumentTag { Name = "ToDo" });
            await db.SaveChangesAsync(Ct);
        }

        var saved = await tags.SaveAsync(
            new TagDraft(null, null, new TagDefinition("Bezahlt") { Rule = "Bezahlte Rechnungen.", Mode = TagMode.Prefill }), Ct);

        Assert.True(saved.Saved);
        var catalog = await tags.CatalogAsync(Ct);
        Assert.Equal(TagMode.Manual, catalog.Find("Bezahlt")?.Mode);
        Assert.Equal(TagMode.Manual, catalog.Find("ToDo")?.Mode);
    }

    [Fact]
    public async Task A_tag_that_a_document_carries_is_not_removed()
    {
        await using var kenny = await KennyAsync();
        var tags = kenny.GetRequired<TagStore>();
        await using (var db = kenny.Database())
        {
            var document = new Document
            {
                Id = Guid.NewGuid(),
                Source = "test",
                SourceItemId = "tag-in-use",
                SourcePart = 1,
                OwnerId = await db.Accounts.Select(account => account.Id).FirstAsync(Ct),
                Title = "Synthetisches Dokument",
                FiledAt = TimeProvider.System.GetUtcNow(),
            };
            document.Tags.Add(await db.Set<DocumentTag>().SingleAsync(tag => tag.Name == "Versicherung", Ct));
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }
        var listed = await tags.ListAsync(Ct);
        var used = listed.Single(tag => tag.Definition.Name == "Versicherung");
        var unused = listed.Single(tag => tag.Definition.Name == "Fahrzeug");

        var refused = await tags.RemoveAsync(used.Id, used.Snapshot, Ct);
        var removed = await tags.RemoveAsync(unused.Id, unused.Snapshot, Ct);

        Assert.Equal(TagProblem.InUse, refused.Problem);
        Assert.True(removed.Saved);
        await using var check = kenny.Database();
        Assert.Equal("Versicherung", (await check.Documents.Include(d => d.Tags).SingleAsync(Ct)).Tags.Single().Name);
        Assert.False(await check.Set<DocumentTag>().AnyAsync(tag => tag.Name == "Fahrzeug", Ct));
    }

    [Fact]
    public async Task A_yearly_definition_is_not_offered_for_assignment()
    {
        await using var kenny = await KennyAsync();

        var names = await kenny.GetRequired<TagStore>().NamesAsync(Ct);

        Assert.Contains("Versicherung", names);
        Assert.DoesNotContain("Nebenkosten JJJJ", names);
    }

    [Fact]
    public async Task Importing_the_context_rules_adds_missing_tags_and_keeps_existing_ones()
    {
        await using var kenny = new JobHarness(null, o => o.Context.File = JobHarness.ParityContext);
        await kenny.PrepareAsync();
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        var tags = kenny.GetRequired<TagStore>();
        await tags.SaveAsync(new TagDraft(null, null, new TagDefinition("Versicherung") { Rule = "Eigene Regel." }), Ct);
        var importable = await tags.ImportableAsync(Ct);

        var first = await tags.ImportContextRulesAsync(Ct);
        var second = await tags.ImportContextRulesAsync(Ct);

        Assert.True(importable > 0);
        Assert.Equal(new TagImportResult(importable, 1), first);
        Assert.Equal(new TagImportResult(0, importable + 1), second);
        Assert.Equal(0, await tags.ImportableAsync(Ct));
        Assert.Equal("Eigene Regel.", (await tags.CatalogAsync(Ct)).Find("Versicherung")!.Rule);
    }

    [Fact]
    public async Task The_names_of_the_archive_context_become_tags_that_match_how_documents_write_them()
    {
        await using var kenny = await ExampleKennyAsync();

        var catalog = await kenny.GetRequired<TagStore>().CatalogAsync(Ct);

        var matched = TagTextMatcher.Match(catalog, "Erika Mustermann, Beispielstraße 1, Kennzeichen B-XY 123")
            .Select(match => match.Definition).Order(StringComparer.Ordinal);
        Assert.Equal(["Erika", "Familienauto", "Musterweg", "Wohnung Beispielstadt"], matched);
        var person = catalog.Find("Erika")!;
        Assert.Equal(("Person nur taggen, wenn sie im Dokument direkt betroffen ist.", TagReach.Direct, TagMode.Prefill),
            (person.Rule, person.Reach, person.Mode));
    }

    [Fact]
    public async Task A_context_name_never_replaces_a_definition_and_a_removed_tag_stays_removed()
    {
        await using var kenny = await ExampleKennyAsync(async db =>
        {
            db.AddRange(new DocumentTag { Name = "Erika", Rule = "Eigene Regel." }, new DocumentTag { Name = "Max" });
            await db.SaveChangesAsync(Ct);
        });
        var tags = kenny.GetRequired<TagStore>();

        var first = await tags.ListAsync(Ct);
        var vehicle = first.Single(tag => tag.Definition.Name == "Wohnmobil");
        Assert.True((await tags.RemoveAsync(vehicle.Id, vehicle.Snapshot, Ct)).Saved);
        var second = await tags.ListAsync(Ct);

        Assert.Equal(("Eigene Regel.", 0), (first.Single(t => t.Definition.Name == "Erika").Definition.Rule,
            first.Single(t => t.Definition.Name == "Erika").Definition.Subjects.Count));
        Assert.Equal("Max Mustermann", Assert.Single(first.Single(t => t.Definition.Name == "Max").Definition.Subjects).Terms.Single());
        Assert.DoesNotContain(second, tag => tag.Definition.Name == "Wohnmobil");
    }

    static async Task<JobHarness> ExampleKennyAsync(Func<Kenny.Core.Data.KennyDb, Task>? seed = null)
    {
        var kenny = new JobHarness(null, o => o.Context.File = Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json"));
        await kenny.PrepareAsync();
        await kenny.GetRequired<ArchiveContextStore>().InitializeAsync(Ct);
        Assert.True((await kenny.Accounts.CreateAsync("erika", null, "lange-passphrase-1", isAdmin: true, actorId: null, Ct)).Succeeded);
        if (seed is not null)
        {
            await using var db = kenny.Database();
            await seed(db);
        }
        return kenny;
    }

    [Fact]
    public async Task The_migration_turns_the_stored_tag_rules_into_definitions()
    {
        using var database = PostgresFixture.Instance.CreateDatabase(empty: true);
        await using var db = database.CreateDbContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261221163314_AddAccountLanguage", Ct);
        var context = new JsonObject
        {
            ["tagregeln"] = new JsonObject
            {
                ["Versicherung"] = "Policen  und\nBeitragsrechnungen.",
                ["Steuer JJJJ"] = "Belege für die Steuererklärung.",
                ["Bezahlt"] = "Bezahlte Rechnungen.",
                ["Verloren"] = "Fehlte nach einem Zurücksetzen.",
            },
        }.ToJsonString();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO settings (key, json, changed_by, changed) VALUES ('archive-context', {context}::jsonb, 'import', now());
            INSERT INTO document_tags (name) VALUES ('Versicherung'), ('Steuer JJJJ'), ('Bezahlt'), ('Von Hand');
            """, Ct);

        await migrator.MigrateAsync(cancellationToken: Ct);

        var tags = await db.Set<DocumentTag>().AsNoTracking().ToDictionaryAsync(tag => tag.Name, Ct);
        Assert.Equal(("Policen und Beitragsrechnungen.", TagMode.Prefill), (tags["Versicherung"].Rule, tags["Versicherung"].Mode));
        Assert.Equal(TagMode.Suggest, tags["Steuer JJJJ"].Mode);
        Assert.Equal(TagMode.Manual, tags["Bezahlt"].Mode);
        Assert.Equal("Fehlte nach einem Zurücksetzen.", tags["Verloren"].Rule);
        Assert.Equal("", tags["Von Hand"].Rule);
    }
}
