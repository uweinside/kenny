using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Paperless;
using Kenny.Core.Research;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.FakeScanner;
using Kenny.Tests.Data;
using Kenny.Tests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Maintenance;

public sealed class DevelopmentResetTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Wiping_cost_history_preserves_the_daily_limit_without_preserving_request_history()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var limit = (await fixture.Spending.SummaryAsync(Ct)).DailyLimitUsd;
        Assert.True(limit > 0);
        await fixture.Spending.RecordAsync("synthetic", CostKind.Chat, 1, limit, Ct);
        Assert.False(await fixture.Spending.FitsAsync(0.01m, Ct));

        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));

        Assert.Equal(limit, (await fixture.Spending.SummaryAsync(Ct)).TodayUsd);
        Assert.False(await fixture.Spending.FitsAsync(0.01m, Ct));
        Assert.Null(await fixture.Spending.ReserveAsync(AiTaskSource.ForJob("synthetic"), null,
            "Mistral", "synthetic", CostKind.Chat, 1, 0.01m, Ct));
        await using var db = fixture.Database.CreateDbContext();
        Assert.Empty(await db.Costs.ToListAsync(Ct));
        Assert.All(await db.Accounts.ToListAsync(Ct), account =>
        {
            Assert.Equal(fixture.Options.Mistral.DailyLimitUsd, account.DailySpendFloorMicroUsd / 1_000_000m);
            Assert.Equal(DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().Date), account.DailySpendFloorDate);
        });
    }

    [Fact]
    public async Task Reset_removes_data_and_files_but_keeps_accounts_and_the_host_running()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var jobId = JobFolders.NewId();
        var folder = Path.Combine(fixture.Options.Jobs.Folder, jobId);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "page-001.jpg"), "synthetic", Ct);
        int tagId;
        int fieldId;
        await using (var db = fixture.Database.CreateDbContext())
        {
            db.Jobs.Add(new Job { Id = jobId, User = "admin", Scanner = "fake", Preset = "fake" });
            var tag = new DocumentTag { Name = "Synthetic" };
            var defined = new DocumentTag { Name = "Synthetic rule", Rule = "Synthetische Regel." };
            var field = new DocumentField { Name = "Synthetic field", Kind = DocumentFieldKind.Text };
            db.AddRange(tag, defined, field);
            db.Settings.Add(new SettingRow { Key = "general", Json = "{}", ChangedBy = "admin", Changed = DateTimeOffset.UtcNow });
            db.Costs.Add(new Cost { Time = DateTimeOffset.UtcNow, MicroUsd = 100 });
            db.AiTaskRuns.Add(new AiTaskRun
            {
                Name = "synthetic",
                Provider = "synthetic",
                Model = "synthetic",
                CheckVersion = "1",
                Started = DateTimeOffset.UtcNow
            });
            db.PaperlessImportJobs.Add(new PaperlessImportJob
            {
                OwnerId = admin.Id,
                SourceNamespace = "test",
                PlanSha256 = new string('a', 64)
            });
            db.ResearchWorkspaces.Add(new ResearchWorkspace { AccountId = admin.Id, StateJson = "{}" });
            db.CorrectionRules.Add(new CorrectionRule
            {
                OwnerId = admin.Id,
                Target = CorrectionRuleTarget.Title,
                Match = "before",
                Replacement = "after"
            });
            await db.SaveChangesAsync(Ct);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE synthetic_module (id integer PRIMARY KEY); INSERT INTO synthetic_module VALUES (1);", Ct);
            tagId = tag.Id;
            fieldId = field.Id;
        }
        var blobs = new ArchiveBlobStore(fixture.Options.Archive.Folder);
        var writer = new DocumentWriter(fixture.Database, blobs, TimeProvider.System);
        using var original = new MemoryStream("synthetic original"u8.ToArray());
        using var preview = new MemoryStream(FakePages.Jpeg(1, 75, "RGB24"));
        var filing = new DocumentFiling(new("test", "1", 1), admin.Id, "Synthetic",
            [new(1, 1, [new(PageTextEngine.Tesseract, "Synthetic text")])],
            [
                new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)]),
                new(DocumentAssetKind.Preview, "image/jpeg", preview, [new(1, 1)]),
            ])
        {
            TagIds = [tagId],
            Fields = [new(fieldId, Text: "Synthetic value")],
        };
        await writer.FileAsync(filing, Ct);
        var blob = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Options.Archive.Folder, "originals")));
        var derivative = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Options.Archive.Folder, "derivatives")));
        var thumbnails = new ArchiveThumbnails(blobs);
        await thumbnails.GetAsync(Path.GetFileName(derivative), Ct);
        var thumbnail = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Options.Archive.Folder, "thumbnails-v1")));

        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.False(fixture.Lifetime.ApplicationStopping.IsCancellationRequested);

        await using var result = fixture.Database.CreateDbContext();
        Assert.Empty(await result.Jobs.ToListAsync(Ct));
        Assert.Empty(await result.Documents.ToListAsync(Ct));
        Assert.Single(await result.Accounts.ToListAsync(Ct));
        Assert.Empty(await result.Settings.ToListAsync(Ct));
        Assert.Empty(await result.Costs.ToListAsync(Ct));
        Assert.Empty(await result.AiTaskRuns.ToListAsync(Ct));
        Assert.Empty(await result.CorrectionRules.ToListAsync(Ct));
        Assert.Empty(await result.PaperlessImportJobs.ToListAsync(Ct));
        Assert.Empty(await result.ResearchWorkspaces.ToListAsync(Ct));
        Assert.Empty(await result.Set<DocumentField>().ToListAsync(Ct));
        Assert.Equal(DefaultTags.For("en").Select(tag => tag.Name).Order(StringComparer.Ordinal),
            (await result.Set<DocumentTag>().Select(tag => tag.Name).ToListAsync(Ct)).Order(StringComparer.Ordinal));
        Assert.Equal(0, await result.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS \"Value\" FROM synthetic_module").SingleAsync(Ct));
        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(blob));
        Assert.False(File.Exists(derivative));
        Assert.False(File.Exists(thumbnail));
    }

    [Fact]
    public async Task Reset_requires_an_active_admin_and_exact_confirmation_in_every_environment()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var user = (await fixture.Accounts.CreateAsync("reader", null, "synthetic-password-2", false, admin.Id, Ct)).Account;
        Assert.NotNull(user);
        Assert.Equal(ResetResult.Refused, await fixture.Reset.ResetAsync(user, "DELETE DOCUMENTS", Ct));
        Assert.Equal(ResetResult.Refused, await fixture.Reset.ResetAsync(admin, "delete documents", Ct));
        Assert.Equal(ResetResult.Refused, await fixture.Reset.ResetAsync(admin with { SecurityStamp = "stale" }, "DELETE DOCUMENTS", Ct));
        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.False(fixture.Lifetime.ApplicationStopping.IsCancellationRequested);
        await using var db = fixture.Database.CreateDbContext();
        Assert.Empty(await db.Settings.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_wipe_loads_the_default_tags_in_the_language_of_the_admin_and_new_work_keeps_them()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        // The cached sign-in still says English; the account decides.
        Assert.True((await fixture.Accounts.SetLanguageAsync(admin.Id, "de", Ct)).Succeeded);

        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        await fixture.Runner.StartAsync("synthetic", "unknown", "unknown", Ct);

        await using var db = fixture.Database.CreateDbContext();
        var tags = await db.Set<DocumentTag>().ToDictionaryAsync(tag => tag.Name, Ct);
        Assert.Equal(DefaultTags.For("de").Select(tag => tag.Name).ToHashSet(), tags.Keys.ToHashSet());
        // The names of the context are tags again as soon as tags are read.
        var listed = await fixture.Tags.ListAsync(Ct);
        Assert.Contains(listed, tag => tag.Definition.Name == "Erika" && tag.Definition.Subjects.Count == 1);
        Assert.Equal(TagMode.Suggest, tags["Steuer"].Mode);
        Assert.True(tags["Gesundheit"].Rule.Length > 0 && tags["Gesundheit"].Exclusion.Length > 0);
    }

    [Fact]
    public async Task Another_kenny_process_blocks_the_reset_without_deleting_anything()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var folder = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId());
        Directory.CreateDirectory(folder);
        await using var other = await DatabaseLease.AcquireAsync(fixture.Database.Connection, Ct);

        Assert.Equal(ResetResult.Busy, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.True(Directory.Exists(folder));
        await other.DisposeAsync();
        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Reset_waits_for_interrupted_background_work_before_removing_data()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var folder = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId());
        Directory.CreateDirectory(folder);
        using var background = await fixture.Gate.EnterBackgroundAsync(Ct);

        var reset = fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct);

        Assert.True(background.CancellationToken.IsCancellationRequested);
        Assert.False(reset.IsCompleted);
        Assert.True(Directory.Exists(folder));
        background.Dispose();
        Assert.Equal(ResetResult.Completed, await reset);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Active_work_refuses_a_reset_without_removing_data()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var folder = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId());
        Directory.CreateDirectory(folder);

        using (fixture.Gate.TryEnter())
            Assert.Equal(ResetResult.Busy, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));

        Assert.True(Directory.Exists(folder));
        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Startup_completes_pending_resets_with_their_original_scope(int version)
    {
        await using var fixture = new Fixture();
        await fixture.CreateUserAsync(true);
        var folder = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId());
        Directory.CreateDirectory(folder);
        await using (var db = fixture.Database.CreateDbContext())
        {
            db.Settings.Add(new SettingRow
            {
                Key = "development-document-reset",
                Json = JsonSerializer.Serialize(new
                {
                    State = "pending",
                    Jobs = fixture.Options.Jobs.Folder,
                    Archive = fixture.Options.Archive.Folder,
                    Version = version,
                    Language = "de"
                }),
                ChangedBy = "synthetic",
                Changed = DateTimeOffset.UtcNow
            });
            db.Costs.Add(new Cost { Time = DateTimeOffset.UtcNow, MicroUsd = 100 });
            await db.SaveChangesAsync(Ct);
        }

        Assert.True(await fixture.Reset.CompletePendingAsync(fixture.Lease, Ct));
        Assert.False(Directory.Exists(folder));
        await using var result = fixture.Database.CreateDbContext();
        Assert.Single(await result.Accounts.ToListAsync(Ct));
        Assert.Equal(version == 0 ? 1 : 0, await result.Costs.CountAsync(Ct));
        Assert.Equal(version == 0 ? 1 : 0,
            await result.Settings.CountAsync(row => row.Key == "development-document-reset", Ct));
        // Version 0 kept defined tags; version 1 starts again in the language stored with the request.
        Assert.Equal(version == 1, await result.Set<DocumentTag>().AnyAsync(tag => tag.Name == "Gesundheit", Ct));
    }

    [Fact]
    public async Task Wiped_settings_and_context_are_usable_again_without_restarting()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        await fixture.Settings.SaveGeneralAsync(new GeneralSettings { RetentionDays = 17 }, "synthetic", Ct);
        Assert.Equal(17, fixture.Settings.General.RetentionDays);

        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));

        Assert.Null(fixture.Settings.General.RetentionDays);
        Assert.Null(fixture.ArchiveContext.Change);
        Assert.True((await fixture.ArchiveContext.SaveAsync(fixture.ArchiveContext.Json, "synthetic", Ct)).Saved);
        Assert.NotNull(fixture.ArchiveContext.Change);
    }

    [Fact]
    public async Task Starting_new_work_restores_the_configured_vocabulary_after_a_wipe()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        await using (var before = fixture.Database.CreateDbContext())
            Assert.Empty(await before.Settings.ToListAsync(Ct));

        var result = await fixture.Runner.StartAsync("synthetic", "unknown", "unknown", Ct);

        Assert.Equal(JobCommandResult.UnknownScanner, result.Result);
        await using var after = fixture.Database.CreateDbContext();
        Assert.True(await after.Settings.AnyAsync(row => row.Key == "archive-context", Ct));
        Assert.NotEmpty(await after.Set<DocumentType>().ToListAsync(Ct));
    }

    [Fact]
    public async Task Unexpected_storage_entries_block_the_reset_before_any_deletion()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var folder = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId());
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(fixture.Options.Archive.Folder);
        var unexpected = Path.Combine(fixture.Options.Archive.Folder, "unexpected");
        await File.WriteAllTextAsync(unexpected, "synthetic", Ct);
        Assert.Equal(ResetResult.Failed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.True(Directory.Exists(folder));
        File.Delete(unexpected);
        Assert.Equal(ResetResult.Completed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Protected_paths_and_changed_storage_prevent_a_reset()
    {
        await using var fixture = new Fixture();
        var admin = await fixture.CreateUserAsync(true);
        var context = fixture.Options.Context.File;
        fixture.Options.Context.File = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId(), "context.json");
        Assert.Equal(ResetResult.Failed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.False(fixture.Lifetime.ApplicationStopping.IsCancellationRequested);
        fixture.Options.Context.File = context;
        Directory.CreateDirectory(fixture.Options.Archive.Folder);
        var unexpected = Path.Combine(fixture.Options.Archive.Folder, "unexpected");
        await File.WriteAllTextAsync(unexpected, "synthetic", Ct);
        Assert.Equal(ResetResult.Failed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        File.Delete(unexpected);
        fixture.Options.Jobs.Folder = Path.Combine(fixture.Options.Jobs.Folder, "different");
        Assert.Equal(ResetResult.Refused, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Reset.CompletePendingAsync(fixture.Lease, Ct));
    }

    [Fact]
    public async Task A_link_inside_a_job_refuses_the_reset_without_touching_its_target()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "This test requires Unix symbolic links.");
        await using var fixture = new Fixture();
        using var outside = new TempFolder();
        var admin = await fixture.CreateUserAsync(true);
        var folder = Path.Combine(fixture.Options.Jobs.Folder, JobFolders.NewId());
        Directory.CreateDirectory(folder);
        var target = Path.Combine(outside.Path, "synthetic");
        await File.WriteAllTextAsync(target, "synthetic", Ct);
        File.CreateSymbolicLink(Path.Combine(folder, "link"), target);
        Assert.Equal(ResetResult.Failed, await fixture.Reset.ResetAsync(admin, "DELETE DOCUMENTS", Ct));
        Assert.True(File.Exists(target));
        Assert.True(Directory.Exists(folder));
    }

    sealed class Fixture : IAsyncDisposable
    {
        readonly TempFolder _folder = new();
        readonly KennyWebFactory _app;

        public Fixture()
        {
            Database = PostgresFixture.Instance.CreateDatabase();
            var settings = Database.Settings.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
            settings["Kenny:Jobs:Folder"] = Path.Combine(_folder.Path, "jobs");
            settings["Kenny:Archive:Folder"] = Path.Combine(_folder.Path, "archive");
            settings["Kenny:SignIn:KeyFolder"] = Path.Combine(_folder.Path, "keys");
            var context = Path.Combine(_folder.Path, "context.json");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json"), context);
            settings["Kenny:Context:File"] = context;
            _app = new KennyWebFactory(settings, environment: "Production");
            var services = _app.Services;
            Options = services.GetRequiredService<IOptions<KennyOptions>>().Value;
            Accounts = services.GetRequiredService<AccountService>();
            Reset = services.GetRequiredService<DevelopmentReset>();
            Gate = services.GetRequiredService<OperationGate>();
            Settings = services.GetRequiredService<SettingsStore>();
            ArchiveContext = services.GetRequiredService<ArchiveContextStore>();
            Runner = services.GetRequiredService<JobRunner>();
            Spending = services.GetRequiredService<Spending>();
            Tags = services.GetRequiredService<TagStore>();
            Lease = services.GetRequiredService<DatabaseLeaseAccessor>().Current;
            Lifetime = services.GetRequiredService<IHostApplicationLifetime>();
        }

        public TestDatabase Database { get; }
        public KennyOptions Options { get; }
        public AccountService Accounts { get; }
        public DatabaseLease Lease { get; }
        public IHostApplicationLifetime Lifetime { get; }
        public DevelopmentReset Reset { get; }
        public OperationGate Gate { get; }
        public SettingsStore Settings { get; }
        public ArchiveContextStore ArchiveContext { get; }
        public JobRunner Runner { get; }
        public Spending Spending { get; }
        public TagStore Tags { get; }

        public async Task<SignedInUser> CreateUserAsync(bool admin)
        {
            var user = (await Accounts.CreateAsync("admin", null, "synthetic-password-1", admin, null, Ct)).Account;
            Assert.NotNull(user);
            return user;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            Database.Dispose();
            _folder.Dispose();
        }
    }
}
