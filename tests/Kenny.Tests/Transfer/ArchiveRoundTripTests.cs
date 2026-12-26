using System.Text.Json.Nodes;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Core.Transfer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Transfer;

public sealed class ArchiveRoundTripTests
{
    /// <summary>
    /// The columns that a restore deliberately does not bring back, with the reason. Everything else must be equal. A new
    /// column belongs in the export (Transfer/V1) or, with a reason, here and in docs/portable-archive.md.
    /// </summary>
    static readonly Dictionary<string, string> s_excluded = new(StringComparer.Ordinal)
    {
        ["accounts.password_hash"] = "a credential",
        ["accounts.security_stamp"] = "belongs to the sessions of one installation",
        ["accounts.is_admin"] = "exported, but never granted by a restore",
        ["accounts.changed"] = "the restore changed the account",
        ["accounts.created"] = "an account that is already there keeps its own",
        ["accounts.last_sign_in"] = "an account that is already there keeps its own",
        ["accounts.daily_spend_floor_micro_usd"] = "guards the budget of one installation after a reset",
        ["accounts.daily_spend_floor_date"] = "guards the budget of one installation after a reset",
        ["document_embeddings.id"] = "a number that nothing refers to",
        ["pending_removals.*"] = "unfinished file deletions of one installation",
    };

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_fresh_instance_gets_every_row_and_file_back_without_any_outgoing_request()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();

        var status = await b.ImportAsync(archive);

        var expected = Normalize(await a.ReadRowsAsync());
        var actual = Normalize(await b.ReadRowsAsync());
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var (table, rows) in expected)
            Assert.Equal(rows, actual[table]);
        Assert.Equal(a.ReadFiles(), b.ReadFiles());
        Assert.Equal(4, status.Restored!.Documents);

        // What runs in the background of a real Kenny finds nothing left to do.
        using var warmer = b.Get<IEnumerable<IHostedService>>().OfType<DocumentEmbeddingWarmer>().Single();
        Assert.Equal(0, await warmer.SweepAsync(Ct));
        await ((IHostedService)b.Get<JobRunner>()).StartAsync(Ct);
        await ((IHostedService)b.Get<JobRunner>()).StopAsync(Ct);
        Assert.Equal(expected["jobs"], Normalize(await b.ReadRowsAsync())["jobs"]);
        Assert.Equal(0, b.Embeddings.Calls);
        Assert.Equal(0, a.Requests.Count + b.Requests.Count);
    }

    /// <summary>Kenny adds the tags of the archive context once. The new instance has done so too, just by showing them.</summary>
    [Fact]
    public async Task Tags_of_the_context_come_back_as_they_were_and_a_removed_one_stays_removed()
    {
        await using var a = await TransferInstance.CreateAsync();
        var tags = await a.Get<TagStore>().ListAsync(Ct);
        var removed = tags.First(t => t.Definition.Subjects.Count > 0);
        Assert.True((await a.Get<TagStore>().RemoveAsync(removed.Id, removed.Snapshot, Ct)).Saved);
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();
        Assert.Contains(await b.Get<TagStore>().ListAsync(Ct), t => t.Definition.Name == removed.Definition.Name);

        await b.ImportAsync(archive);

        Assert.Equal(tags.Select(t => t.Definition.Name).Except([removed.Definition.Name]).Order(StringComparer.Ordinal),
            (await b.Get<TagStore>().ListAsync(Ct)).Select(t => t.Definition.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_synthetic_archive_uses_every_exported_column()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var rows = await a.ReadRowsAsync();
        await using var db = a.Open();

        var unused = db.Model.GetEntityTypes()
            .SelectMany(type => type.GetProperties().Select(p => (Table: type.GetTableName()!, Column: p.GetColumnName())))
            .Where(c => !s_excluded.ContainsKey($"{c.Table}.{c.Column}") && !s_excluded.ContainsKey($"{c.Table}.*"))
            .Where(c => rows[c.Table].All(row => IsUnset(row[c.Column])))
            .Select(c => $"{c.Table}.{c.Column}").Distinct().Order(StringComparer.Ordinal);

        // A job in a stable state is on no step, and no scan is running; ArchiveExportTests covers those two.
        Assert.Equal(["jobs.scanning", "jobs.step"], unused);
    }

    [Fact]
    public async Task Exporting_the_restored_instance_gives_the_same_contents()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var first = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();
        await b.ImportAsync(first);

        var second = await b.ExportAsync();

        var before = await ArchiveFile.ReadAsync(first);
        var after = await ArchiveFile.ReadAsync(second);
        // The administrator's own account differs by when it was created here, the other one by the role it lost.
        string[] ignored = [ArchiveFormat.Manifest, ArchiveFormat.Checksums, Core.Transfer.V1.DataFiles.Accounts];
        Assert.Equal(before.Names.Except(ignored).Order(StringComparer.Ordinal), after.Names.Except(ignored).Order(StringComparer.Ordinal));
        foreach (var name in before.Names.Except(ignored))
            Assert.Equal(before.Text(name), after.Text(name));
    }

    [Fact]
    public async Task Restored_documents_are_found_only_by_the_people_who_may_see_them()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();
        await b.ImportAsync(archive);

        var search = b.Get<DocumentSearch>();
        var hits = await search.SearchAsync(new() { Text = SyntheticArchive.UniqueWord }, b.Admin, Ct);
        Assert.Equal(SyntheticArchive.Invoice, hits[0].DocumentId);
        Assert.Equal((await a.Get<DocumentSearch>().SearchAsync(new() { Text = SyntheticArchive.UniqueWord }, a.Admin, Ct)).Select(h => h.DocumentId),
            hits.Select(h => h.DocumentId));
        Assert.DoesNotContain(await search.SearchAsync(new() { Text = "Privater" }, b.Admin, Ct), h => h.DocumentId == SyntheticArchive.Letter);
        Assert.Null(await b.Get<DocumentReader>().GetAsync(SyntheticArchive.Letter, b.Admin, Ct));
        var document = await b.Get<DocumentReader>().GetAsync(SyntheticArchive.Invoice, b.Admin, Ct);
        Assert.Equal(SyntheticArchive.Title, document!.Title);
        // Restored settings and context are in effect without a restart.
        Assert.Equal("yyyy-MM-dd", b.Get<IOptionsMonitor<KennyOptions>>().CurrentValue.Display.DateFormat);
        Assert.Equal("Flur", Assert.Single(b.Get<IOptionsMonitor<KennyOptions>>().CurrentValue.Scanners).Name);
        Assert.NotNull(b.Get<ArchiveContextStore>().Current);
    }

    [Fact]
    public async Task People_are_matched_by_name_and_get_neither_a_password_nor_a_role()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var archive = await a.ExportAsync();
        // Here the second person of the archive is the administrator, so every account number is different.
        await using var b = await TransferInstance.CreateAsync(admin: SyntheticArchive.OtherUser.ToUpperInvariant());
        var checkedStatus = await b.UploadAsync(archive);
        Assert.Contains(checkedStatus.Summary!.Warnings, w => w is { Kind: ArchiveWarningKind.AccountsNeedPassword, Detail: TransferInstance.AdminName });
        Assert.Contains(checkedStatus.Summary.Warnings, w => w is { Kind: ArchiveWarningKind.AdministratorsLoseRole, Detail: TransferInstance.AdminName });

        await b.Transfer.RestoreAsync(b.Admin, checkedStatus.Summary.Fingerprint, Ct);
        Assert.Null((await b.FinishAsync()).ImportFailure);

        await using var db = b.Open();
        var accounts = await db.Accounts.OrderBy(x => x.Id).ToListAsync(Ct);
        Assert.Equal(2, accounts.Count);
        Assert.True(accounts[0].IsAdmin);
        Assert.False(accounts[1].IsAdmin);
        Assert.Equal(accounts[1].Id, (await db.Documents.SingleAsync(d => d.Id == SyntheticArchive.Invoice, Ct)).OwnerId);
        Assert.Equal(accounts[0].Id, (await db.Documents.SingleAsync(d => d.Id == SyntheticArchive.Letter, Ct)).OwnerId);
        Assert.Equal(accounts[0].Id, (await db.Set<DocumentCorrection>().SingleAsync(Ct)).ReviewedById);
        var service = b.Get<AccountService>();
        Assert.NotNull(await service.VerifyAsync(SyntheticArchive.OtherUser, TransferInstance.Password, Ct));
        Assert.Null(await service.VerifyAsync(TransferInstance.AdminName, TransferInstance.Password, Ct));
        Assert.Null(await service.VerifyAsync(TransferInstance.AdminName, "", Ct));
    }

    [Fact]
    public async Task An_empty_instance_exports_and_restores()
    {
        await using var a = await TransferInstance.CreateAsync();
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync(language: UiLanguage.German);
        await b.Get<TagStore>().ListAsync(Ct);

        var status = await b.ImportAsync(archive);

        Assert.Equal(0, status.Restored!.Documents);
        Assert.Equal(Normalize(await a.ReadRowsAsync())["document_tags"], Normalize(await b.ReadRowsAsync())["document_tags"]);
        // Nobody has looked at the tags of the first instance yet, so those of the context are still to come in both.
        Assert.Equal((await a.Get<TagStore>().ListAsync(Ct)).Select(t => t.Definition.Name), (await b.Get<TagStore>().ListAsync(Ct)).Select(t => t.Definition.Name));
    }

    [Fact]
    public async Task New_rows_after_a_restore_continue_after_the_restored_numbers()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();
        await using var db = b.Open();
        // Somebody took numbers here before, for example for rows that are gone.
        await db.Database.ExecuteSqlRawAsync("SELECT setval(pg_get_serial_sequence('correspondents', 'id'), 5000)", Ct);
        await b.ImportAsync(archive);

        db.AddRange(new Correspondent { Name = "Neu" }, new DocumentTag { Name = "Neu" }, new DocumentType { Name = "Neu" });
        db.Costs.Add(new() { Kind = Core.Ai.CostKind.Chat, Time = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(5001, (await db.Set<Correspondent>().SingleAsync(c => c.Name == "Neu", Ct)).Id);
    }

    [Fact]
    public async Task Nothing_private_reaches_the_log()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();
        await b.ImportAsync(archive);

        var log = string.Join('\n', a.Log.Concat(b.Log));
        Assert.Contains("Restoring finished", log, StringComparison.Ordinal);
        foreach (var secret in new[] { SyntheticArchive.Title, SyntheticArchive.UniqueWord, SyntheticArchive.OtherUser, "Müll", "Vertraulicher", TransferInstance.Password })
            Assert.DoesNotContain(secret, log, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The rows as text, without the excluded columns and what each installation keeps for itself.</summary>
    static SortedDictionary<string, List<string>> Normalize(SortedDictionary<string, List<JsonObject>> tables)
    {
        var result = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (table, rows) in tables)
        {
            if (s_excluded.ContainsKey(table + ".*"))
                continue;
            result[table] = rows.Where(row => table != "settings" || row["key"]!.GetValue<string>() is not InstanceRestorer.MarkerKey).Select(row =>
            {
                foreach (var column in row.Select(c => c.Key).Where(c => s_excluded.ContainsKey($"{table}.{c}")).ToList())
                    row.Remove(column);
                if (table == "settings" && row["key"]!.GetValue<string>() == "scanners")
                    row["json"]!.AsObject().Remove("Revision"); // Only tells two saves apart.
                return row.ToJsonString();
            }).Order(StringComparer.Ordinal).ToList();
        }
        return result;
    }

    static bool IsUnset(JsonNode? value) => value is null || value.ToJsonString() is "\"\"" or "false" or "0" or "[]";
}
