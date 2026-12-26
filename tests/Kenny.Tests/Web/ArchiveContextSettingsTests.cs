using System.Text.Json.Nodes;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Kenny.Tests.Web;

public sealed class ArchiveContextSettingsTests
{
    static readonly string Example = Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json");
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task First_start_imports_once_and_later_file_changes_are_ignored()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        using var first = Store(database, path);

        await first.InitializeAsync(Ct);
        await File.WriteAllTextAsync(path, Change(file: Example, tag: "Extern geändert"), Ct);
        using var restarted = Store(database, path);
        await restarted.InitializeAsync(Ct);

        Assert.False(restarted.Current!.TagRules.ContainsKey("Extern geändert"));
        await using var db = database.CreateDbContext();
        Assert.False(await db.Set<DocumentTag>().AnyAsync(Ct));
        Assert.True(await db.Set<DocumentField>().AnyAsync(f => f.Name == "Zahlungsbetrag", Ct));
        Assert.True(await db.Set<DocumentType>().AnyAsync(t => t.Name == "Rechnung", Ct));
    }

    [Fact]
    public async Task Saving_updates_the_database_fields_and_exports_omn_on_compatible_json()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        var changed = Change(Example, "Versand", "Lieferadresse");
        using var store = Store(database, path);
        await store.InitializeAsync(Ct);

        var result = await store.SaveAsync(changed, TestUser.Username, Ct);

        Assert.True(result.Saved);
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct));
        var expected = JsonNode.Parse(changed);
        Assert.True(JsonNode.DeepEquals(expected, exported));
        var provider = new ArchiveContextProvider(store, Monitor(path), NullLogger<ArchiveContextProvider>.Instance);
        Assert.True(provider.Get()!.TagRules.ContainsKey("Versand"));
        await using var db = database.CreateDbContext();
        Assert.True(await db.Set<DocumentField>().AnyAsync(f => f.Name == "Lieferadresse", Ct));
        Assert.Equal(TestUser.Username, (await db.Settings.SingleAsync(s => s.Key == ArchiveContextStore.Key, Ct)).ChangedBy);
    }

    [Fact]
    public async Task Read_only_export_directory_keeps_the_database_and_rules_unchanged()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        using var store = Store(database, path);
        await store.InitializeAsync(Ct);
        File.SetUnixFileMode(folder.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await store.SaveAsync(Change(Example, "Versand", "Lieferadresse"), TestUser.Username, Ct);

            Assert.Equal([SettingsProblem.ArchiveExportNotWritable], result.Problems);
            Assert.False(store.Current!.TagRules.ContainsKey("Versand"));
            await using var db = database.CreateDbContext();
            Assert.False(await db.Set<DocumentField>().AnyAsync(f => f.Name == "Lieferadresse", Ct));
            Assert.Equal("import", (await db.Settings.SingleAsync(s => s.Key == ArchiveContextStore.Key, Ct)).ChangedBy);
        }
        finally
        {
            File.SetUnixFileMode(folder.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Invalid_context_is_not_saved_or_exported()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        var original = await File.ReadAllTextAsync(path, Ct);
        using var store = Store(database, path);
        await store.InitializeAsync(Ct);

        var result = await store.SaveAsync("{}", TestUser.Username, Ct);

        Assert.Equal([SettingsProblem.ArchiveContextInvalid], result.Problems);
        Assert.Equal(original, await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task Startup_diagnoses_a_missing_initial_context_file()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = Path.Combine(folder.Path, "context.json");
        using var store = Store(database, path);
        var check = new ArchiveContextCheck(store, NullLogger<ArchiveContextCheck>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(Ct));

        Assert.Contains("Archive context could not be initialised", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_context_change_never_adds_or_removes_a_tag()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        using var store = Store(database, path);
        await store.InitializeAsync(Ct);
        await using (var seed = database.CreateDbContext())
        {
            seed.Add(new DocumentTag { Name = "Versicherung" });
            await seed.SaveChangesAsync(Ct);
        }
        var raw = (JsonObject)JsonNode.Parse(File.ReadAllText(Example))!;
        var rules = (JsonObject)raw["tagregeln"]!;
        rules.Remove("Versicherung");
        rules["Versand"] = "Synthetische Regel";

        var result = await store.SaveAsync(raw.ToJsonString(), TestUser.Username, Ct);

        Assert.True(result.Saved);
        await using var db = database.CreateDbContext();
        Assert.Equal("Versicherung", (await db.Set<DocumentTag>().SingleAsync(Ct)).Name);
    }

    [Fact]
    public async Task A_context_without_tag_rules_is_valid()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        using var store = Store(database, path);
        await store.InitializeAsync(Ct);
        var raw = (JsonObject)JsonNode.Parse(File.ReadAllText(Example))!;
        raw.Remove("tagregeln");

        var result = await store.SaveAsync(raw.ToJsonString(), TestUser.Username, Ct);

        Assert.True(result.Saved);
        Assert.Empty(store.Current!.TagRules);
    }

    [Fact]
    public async Task Removing_a_custom_field_used_by_a_document_is_refused()
    {
        using var folder = new TempFolder();
        using var database = PostgresFixture.Instance.CreateDatabase();
        var path = CopyExample(folder.Path);
        using var store = Store(database, path);
        await store.InitializeAsync(Ct);
        await using (var db = database.CreateDbContext())
        {
            var account = new Account
            {
                Username = "d6-test",
                NormalizedUsername = "D6-TEST",
                DisplayName = "D6 Test",
                PasswordHash = "not-used",
                SecurityStamp = "stamp",
                Created = TimeProvider.System.GetUtcNow(),
                Changed = TimeProvider.System.GetUtcNow(),
            };
            db.Accounts.Add(account);
            await db.SaveChangesAsync(Ct);
            var field = await db.Set<DocumentField>().SingleAsync(f => f.Name == "Rechnungsnummer", Ct);
            var document = new Document
            {
                Id = Guid.NewGuid(),
                Source = "test",
                SourceItemId = "d6-in-use",
                SourcePart = 1,
                OwnerId = account.Id,
                Title = "Synthetisches Dokument",
                FiledAt = TimeProvider.System.GetUtcNow(),
            };
            document.Fields.Add(new DocumentFieldValue { Kind = field.Kind, Field = field, Text = "R-1" });
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }

        var raw = (JsonObject)JsonNode.Parse(File.ReadAllText(Example))!;
        ((JsonObject)raw["zusatzfelder"]!).Remove("Rechnungsnummer");
        var result = await store.SaveAsync(raw.ToJsonString(), TestUser.Username, Ct);

        Assert.Equal([SettingsProblem.ArchiveVocabularyInUse], result.Problems);
        Assert.True(store.Current!.HasCustomField("Rechnungsnummer"));
    }

    static ArchiveContextStore Store(TestDatabase database, string path) =>
        new(database, Monitor(path), TimeProvider.System, NullLogger<ArchiveContextStore>.Instance);

    static StaticMonitor Monitor(string path) =>
        new StaticMonitor(new KennyOptions { Context = { File = path } });

    static string CopyExample(string folder)
    {
        var path = Path.Combine(folder, "context.json");
        File.Copy(Example, path);
        return path;
    }

    static string Change(string file, string tag, string? field = null)
    {
        var raw = (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;
        ((JsonObject)raw["tagregeln"]!)[tag] = "Synthetische Regel";
        if (field is not null)
            ((JsonObject)raw["zusatzfelder"]!)[field] = "Text";
        return raw.ToJsonString();
    }

    sealed class StaticMonitor(KennyOptions value) : IOptionsMonitor<KennyOptions>
    {
        readonly KennyOptions _value = value;

        public KennyOptions CurrentValue => _value;
        public KennyOptions Get(string? name) => _value;
        public IDisposable? OnChange(Action<KennyOptions, string?> listener) => null;
    }
}
