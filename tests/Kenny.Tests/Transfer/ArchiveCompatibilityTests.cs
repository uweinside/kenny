using System.Security.Cryptography;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Transfer;
using Kenny.Core.Transfer.V1;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Transfer;

/// <summary>
/// Archives that people already have must stay importable (docs/portable-archive.md, "Compatibility"). The files in
/// Transfer/Fixtures are never regenerated to make a test pass; a new format version adds new ones beside them.
/// </summary>
public sealed class ArchiveCompatibilityTests
{
    const string Version1 = "kenny-archive-v1.zip";
    const string Version1Sha256 = "7d316456db17cfe4fa5f8f8092275dbf8c4dc881a9f4b75297306aebc81fae5f";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Transfer", "Fixtures", name);

    [Fact]
    public async Task The_version_1_reference_archive_is_the_original() =>
        Assert.Equal(Version1Sha256, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Fixture(Version1), Ct))));

    /// <summary>The expected values are written out, so that a change to the current code cannot change them too.</summary>
    [Fact]
    public async Task The_version_1_reference_archive_is_still_imported_completely()
    {
        await using var kenny = await TransferInstance.CreateAsync();

        var status = await kenny.UploadAsync(Fixture(Version1));

        Assert.Null(status.ImportFailure);
        var summary = status.Summary!;
        Assert.Empty(summary.Blockers);
        Assert.DoesNotContain(summary.Warnings, w => w.Kind == ArchiveWarningKind.UnknownContent);
        Assert.Equal((1, "0.4.0", 4, 1, 3), (summary.FormatVersion, summary.KennyVersion, summary.Documents, summary.TrashedDocuments, summary.Pages));
        await kenny.Transfer.RestoreAsync(kenny.Admin, summary.Fingerprint, Ct);
        Assert.Null((await kenny.FinishAsync()).ImportFailure);

        await using var db = kenny.Open();
        var invoice = await db.Documents.AsSplitQuery().Include(d => d.Correspondent).Include(d => d.Type).Include(d => d.Tags).Include(d => d.Fields).ThenInclude(f => f.Field)
            .Include(d => d.Pages).ThenInclude(p => p.Texts).Include(d => d.Assets).Include(d => d.Corrections).Include(d => d.ReviewEvidence).Include(d => d.Embeddings)
            .SingleAsync(d => d.Id == Guid.Parse("0199a000-0000-7000-8000-000000000001"), Ct);
        Assert.Equal("Rechnung Überlandwerk Größe 日本語 🐕", invoice.Title);
        Assert.Equal(new DateOnly(2023, 12, 31), invoice.DocumentDate);
        Assert.Equal(new DateTimeOffset(2024, 2, 29, 22, 15, 30, 123, 456, TimeSpan.Zero), invoice.FiledAt);
        Assert.Equal(("Überlandwerk \"Nord\" & Söhne", "Rechnung", 2), (invoice.Correspondent?.Name, invoice.Type?.Name, invoice.Revision));
        Assert.Contains(invoice.Tags, t => t.Name == "Haushalt/Straße");
        Assert.Contains(invoice.Fields, f => f is { Kind: DocumentFieldKind.Money, Number: 1234.50m, Currency: "EUR" });
        Assert.Contains(invoice.Fields, f => f is { Field.Name: "Zählerstand", WholeNumber: long.MaxValue });
        Assert.Equal("Seite zwei 日本語", invoice.Pages.Single(p => p.Number == 2).Texts.Single().Text);
        Assert.Contains("\"title\": \"Rechnung Überlandwerk Größe 日本語 🐕\"", Assert.Single(invoice.Corrections).AfterJson, StringComparison.Ordinal);
        Assert.Equal((12, 4), (invoice.ReviewEvidence.Count, invoice.Embeddings.Count));
        Assert.Contains("Volltext aus der Quelle", invoice.SourceMetadataJson, StringComparison.Ordinal);
        await using var original = await kenny.Blobs.OpenOriginalAsync(invoice.Assets.Single(a => a.Kind == DocumentAssetKind.Original).Sha256, Ct);
        using var text = new StreamReader(original);
        Assert.Equal("synthetic invoice original", await text.ReadToEndAsync(Ct));

        Assert.Equal(new DateTimeOffset(2024, 3, 2, 22, 15, 30, 123, 456, TimeSpan.Zero),
            (await db.Documents.SingleAsync(d => d.Title == "Im Papierkorb", Ct)).TrashedAt);
        Assert.Equal("jörg.müller", (await db.Accounts.SingleAsync(a => a.Id != kenny.Admin.Id, Ct)).Username);
        Assert.Equal(6, await db.Jobs.CountAsync(Ct));
        Assert.Equal(ProcessingProblem.Interrupted, (await db.Jobs.SingleAsync(j => j.Id == "0199a000000070008000000000000b02", Ct)).ProcessingProblem);
        Assert.Contains("Vom Menschen korrigiert", await kenny.Jobs.ReadTextAsync("0199a000000070008000000000000a02", JobFolders.ReviewDraft, Ct), StringComparison.Ordinal);
        Assert.Equal((1, 1, 2, 5, 1, 2, 1, 1, 1), (await db.DeletedDocumentSources.CountAsync(Ct), await db.CorrectionRules.CountAsync(Ct),
            await db.Set<Core.Paperless.PaperlessImportCheckpoint>().CountAsync(Ct), await db.Set<Core.Paperless.PaperlessImportIssueRow>().CountAsync(Ct),
            await db.AiTaskRuns.CountAsync(Ct), await db.AiTaskChecks.CountAsync(Ct), await db.Costs.CountAsync(Ct),
            await db.ResearchWorkspaces.CountAsync(Ct), await db.MaintenanceSessions.CountAsync(Ct)));
        Assert.Equal(0, kenny.Requests.Count + kenny.Embeddings.Calls);
    }

    /// <summary>
    /// The published members and enum values of version 1. A line may be added for a new optional member or a new value;
    /// none may disappear or change, because archives with them exist.
    /// </summary>
    [Fact]
    public async Task Published_members_and_values_stay_and_new_members_are_optional()
    {
        var published = await File.ReadAllLinesAsync(Fixture("kenny-archive-v1.members.txt"), Ct);
        var current = Describe().ToList();

        Assert.Empty(published.Except(current, StringComparer.Ordinal));
        Assert.DoesNotContain(current.Except(published, StringComparer.Ordinal), line => line.EndsWith(" required", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_data_file_of_version_1_is_still_read()
    {
        var names = (await ArchiveFile.ReadAsync(Fixture(Version1))).Names.Where(n => n.StartsWith("data/", StringComparison.Ordinal));

        Assert.Equal(names.Order(StringComparer.Ordinal), DataFiles.All.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Writes a reference archive and its member list for a <em>new</em> format version into the folder in
    /// KENNY_REFERENCE_ARCHIVE. Never point it at an existing fixture.
    /// </summary>
    [Fact]
    public async Task Write_a_reference_archive()
    {
        var folder = Environment.GetEnvironmentVariable("KENNY_REFERENCE_ARCHIVE");
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "Set KENNY_REFERENCE_ARCHIVE to a new folder to write a reference archive.");
        await using var kenny = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(kenny);
        await SyntheticArchive.SeedRunningJobsAsync(kenny);
        var name = $"kenny-archive-v{ArchiveFormat.CurrentVersion}";
        File.Copy(await kenny.ExportAsync(), Path.Combine(folder!, name + ".zip"));
        await File.WriteAllLinesAsync(Path.Combine(folder!, name + ".members.txt"), Describe(), Ct);
    }

    /// <summary>One line for each member, "type.member: type [required]", and for each enum value.</summary>
    static IEnumerable<string> Describe()
    {
        var types = typeof(Manifest).Assembly.GetTypes().Where(t => t.Namespace == typeof(Manifest).Namespace && t.IsClass && t.GetProperty("EqualityContract",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) is not null).ToList();
        var members = types.SelectMany(t => ArchiveFormat.Strict.GetTypeInfo(t).Properties.Select(p => (Type: t, Member: p))).ToList();
        return members.Select(m => $"{m.Type.Name}.{m.Member.Name}: {Name(m.Member.PropertyType)}{(m.Member.IsRequired ? " required" : "")}")
            .Concat(members.Select(m => Nullable.GetUnderlyingType(m.Member.PropertyType) ?? m.Member.PropertyType).Where(t => t.IsEnum).Distinct()
                .SelectMany(t => Enum.GetNames(t).Select(n => $"{t.Name} = {n}")))
            .Order(StringComparer.Ordinal);
    }

    static string Name(Type type) => Nullable.GetUnderlyingType(type) is { } inner ? Name(inner)
        : type.IsGenericType ? $"list of {Name(type.GetGenericArguments()[0])}" : type.Name;
}
