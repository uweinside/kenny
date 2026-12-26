using System.IO.Compression;
using System.Text.Json.Nodes;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Transfer;
using Kenny.Core.Transfer.V1;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Transfer;

public sealed class ArchiveExportTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_archive_explains_itself_and_keeps_originals_under_their_checksum()
    {
        await using var a = await SeededAsync();

        var path = await a.ExportAsync();

        Assert.Matches(@"^kenny-export-\d{4}-\d{2}-\d{2}T\d{6}Z\.zip$", Path.GetFileName(path));
        var file = await ArchiveFile.ReadAsync(path);
        Assert.Contains("NOT ENCRYPTED", file.Text(ArchiveFormat.Readme), StringComparison.Ordinal);
        var manifest = JsonNode.Parse(file.Text(ArchiveFormat.Manifest))!;
        Assert.Equal(ArchiveFormat.Name, manifest["format"]!.GetValue<string>());
        Assert.False(manifest["encrypted"]!.GetValue<bool>());
        Assert.Contains("Überlandwerk Größe 日本語", file.Text(DataFiles.Documents), StringComparison.Ordinal);
        Assert.DoesNotContain("password", file.Text(DataFiles.Accounts), StringComparison.OrdinalIgnoreCase);
        var first = JsonNode.Parse(file.Text(DataFiles.Documents).Split('\n')[0])!;
        Assert.Equal("synthetic invoice original", file.Text(first["assets"]![0]!["file"]!.GetValue<string>()));
        // Large files are stored, not compressed again.
        await using var zip = await ZipFile.OpenReadAsync(path, Ct);
        Assert.All(zip.Entries.Where(e => e.FullName.StartsWith("files/originals/", StringComparison.Ordinal)), e => Assert.Equal(e.Length, e.CompressedLength));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task Running_scans_and_processing_come_back_stopped_with_their_pages()
    {
        await using var a = await SeededAsync();
        await SyntheticArchive.SeedRunningJobsAsync(a);
        await File.WriteAllTextAsync(Path.Combine(a.Folder, "jobs", SyntheticArchive.ScanningJob, ".tmp-half"), "half a page", Ct);
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();

        var summary = (await b.UploadAsync(archive)).Summary!;
        Assert.Contains(summary.Warnings, w => w is { Kind: ArchiveWarningKind.InterruptedJobs, Count: 2 });
        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);
        Assert.Null((await b.FinishAsync()).ImportFailure);

        await using var restored = b.Open();
        var scan = await restored.Jobs.SingleAsync(j => j.Id == SyntheticArchive.ScanningJob, Ct);
        Assert.Equal((JobState.Scanning, false, ScanProblem.Interrupted, 2), (scan.State, scan.Scanning, scan.ScanProblem, scan.Pages));
        var stopped = await restored.Jobs.SingleAsync(j => j.Id == SyntheticArchive.ProcessingJob, Ct);
        Assert.Equal((JobState.Failed, ProcessingProblem.Interrupted, null), (stopped.State, stopped.ProcessingProblem, stopped.Step));
        Assert.Equal(2, b.Jobs.Pages(SyntheticArchive.ScanningJob).Count);
        Assert.DoesNotContain(b.ReadFiles().Keys, f => f.Contains(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_open_job_that_changes_during_the_snapshot_is_read_again()
    {
        await using var a = await SeededAsync();
        var free = a.Space.FreeSpace;
        // The free space is first asked when the snapshot exists and the open jobs are about to be copied.
        a.Space.FreeSpace = folder =>
        {
            a.Space.FreeSpace = free;
            a.Get<JobStore>().UpdateAsync(SyntheticArchive.ReviewJob, j => j.BlankPages = 7, Ct).GetAwaiter().GetResult();
            return free(folder);
        };

        var jobs = (await ArchiveFile.ReadAsync(await a.ExportAsync())).Text(DataFiles.Jobs);

        Assert.Contains(a.Log, l => l.Contains("Export snapshot 1 was discarded", StringComparison.Ordinal));
        Assert.Contains("\"blankPages\":7,", jobs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Documents_filed_while_the_export_runs_wait_for_the_next_one_and_garbage_collection_waits_too()
    {
        await using var a = await SeededAsync();
        var free = a.Space.FreeSpace;
        TrashCollectionResult? collected = null;
        // The free space is first asked when the snapshot exists and nothing has been copied.
        a.Space.FreeSpace = folder =>
        {
            a.Space.FreeSpace = free;
            using var original = new MemoryStream([7, 7, 7]);
            a.Get<DocumentWriter>().FileAsync(new DocumentFiling(new("test", "late", 1), a.Admin.Id, "Zu spät", [],
                [new(DocumentAssetKind.Original, "application/pdf", original, [])]), Ct).GetAwaiter().GetResult();
            var preview = a.Get<TrashCollector>().PreviewAsync(a.Admin, Ct).GetAwaiter().GetResult()!;
            collected = a.Get<TrashCollector>().RunAsync(a.Admin, TrashCollector.Confirmation, preview.Documents, preview.LatestTrashedAt, Ct).GetAwaiter().GetResult();
            return free(folder);
        };

        var file = await ArchiveFile.ReadAsync(await a.ExportAsync());

        Assert.Equal(TrashCollectionStatus.Busy, collected!.Status);
        Assert.DoesNotContain("Zu spät", file.Text(DataFiles.Documents), StringComparison.Ordinal);
        Assert.Contains("Im Papierkorb", file.Text(DataFiles.Documents), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_or_damaged_original_fails_the_export_and_names_the_document(bool missing)
    {
        await using var a = await SeededAsync();
        await using var db = a.Open();
        var sha256 = await db.Set<DocumentAsset>().Where(x => x.DocumentId == SyntheticArchive.Trashed).Select(x => x.Sha256).SingleAsync(Ct);
        var blob = Path.Combine(a.Folder, "archive", "originals", sha256);
        if (missing)
            File.Delete(blob);
        else
            await File.WriteAllTextAsync(blob, "synthetic scam", Ct);

        await a.Transfer.StartExportAsync(a.Admin, Ct);
        var status = await a.FinishAsync();

        Assert.Equal(new(TransferProblem.SourceFileDamaged, $"archive/{SyntheticArchive.Trashed}"), status.ExportFailure);
        Assert.Null(status.Export);
        AssertNoExportFiles(a);
    }

    [Theory]
    [InlineData(SyntheticArchive.ReviewJob, JobFolders.OriginalPdf)]
    [InlineData(SyntheticArchive.FailedJob, "page-001.jpg")]
    [InlineData(SyntheticArchive.ProcessingJob, "page-001.jpg")]
    public async Task An_open_job_without_its_source_fails_the_export_and_is_named(string job, string file)
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        await SyntheticArchive.SeedRunningJobsAsync(a);
        File.Delete(Path.Combine(a.Folder, "jobs", job, file));

        await a.Transfer.StartExportAsync(a.Admin, Ct);

        Assert.Equal(new(TransferProblem.SourceFileDamaged, "jobs/" + job), (await a.FinishAsync()).ExportFailure);
    }

    /// <summary>Processing a job again deletes its results first and saves its row afterwards.</summary>
    [Fact]
    public async Task An_export_waits_for_a_job_that_is_just_changing()
    {
        await using var a = await SeededAsync();
        await using var db = a.Open();
        await using var change = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM jobs WHERE id = {SyntheticArchive.ReviewJob} FOR UPDATE", Ct);
        a.Jobs.Remove(SyntheticArchive.ReviewJob, JobFolders.AiReply);

        await a.Transfer.StartExportAsync(a.Admin, Ct);
        await Task.WhenAny(a.Transfer.WaitAsync(), Task.Delay(TimeSpan.FromSeconds(2), Ct));
        await db.Database.ExecuteSqlAsync($"UPDATE jobs SET state = 'Failed', updated = now() WHERE id = {SyntheticArchive.ReviewJob}", Ct);
        await change.CommitAsync(Ct);

        var export = (await a.FinishAsync()).Export!;
        var archive = await ArchiveFile.ReadAsync((await a.Transfer.OpenExportAsync(a.Admin, export.Id, Ct))!.Value.Path);
        var job = archive.Text(DataFiles.Jobs).Split('\n').Single(l => l.Contains(SyntheticArchive.ReviewJob, StringComparison.Ordinal));
        Assert.Equal("Failed", JsonNode.Parse(job)!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_damaged_copy_of_an_upload_that_is_still_open_fails_the_export()
    {
        await using var a = await SeededAsync();
        await a.Jobs.WriteTextAsync(SyntheticArchive.ReviewJob, JobFolders.OriginalPdf, "damaged", Ct);

        await a.Transfer.StartExportAsync(a.Admin, Ct);

        Assert.Equal(new(TransferProblem.SourceFileDamaged, "jobs/" + SyntheticArchive.ReviewJob), (await a.FinishAsync()).ExportFailure);
    }

    [Fact]
    public async Task Exports_within_one_second_get_names_of_their_own()
    {
        await using var a = await TransferInstance.CreateAsync();

        var names = new List<string>();
        for (var i = 0; i < 3; i++)
            names.Add(Path.GetFileName(await a.ExportAsync()));

        Assert.Equal(3, names.Distinct().Count());
    }

    [Fact]
    public async Task Without_enough_space_nothing_is_written()
    {
        await using var a = await SeededAsync();
        a.Space.FreeSpace = _ => TransferFolder.Reserve + 10;

        await a.Transfer.StartExportAsync(a.Admin, Ct);

        Assert.Equal(new(TransferProblem.NotEnoughSpace), (await a.FinishAsync()).ExportFailure);
        AssertNoExportFiles(a);
    }

    [Fact]
    public async Task A_cancelled_export_leaves_nothing_and_a_failed_one_keeps_the_previous_archive()
    {
        await using var a = await SeededAsync();
        var free = a.Space.FreeSpace;
        a.Space.FreeSpace = folder =>
        {
            a.Transfer.CancelAsync(a.Admin, Ct).GetAwaiter().GetResult();
            return free(folder);
        };
        await a.Transfer.StartExportAsync(a.Admin, Ct);
        var status = await a.FinishAsync();
        Assert.Equal((null, null, TransferActivity.None), (status.Export, status.ExportFailure, status.Activity));
        AssertNoExportFiles(a);

        a.Space.FreeSpace = free;
        var kept = await a.ExportAsync();
        a.Space.FreeSpace = _ => 0;
        await a.Transfer.StartExportAsync(a.Admin, Ct);
        status = await a.FinishAsync();
        Assert.Equal(TransferProblem.NotEnoughSpace, status.ExportFailure?.Problem);
        Assert.Equal(Path.GetFileName(kept), status.Export?.FileName);
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public async Task An_export_survives_a_restart_but_a_partial_file_and_an_expired_one_do_not()
    {
        await using var a = await SeededAsync();
        var path = await a.ExportAsync();
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "kenny-export-2020-01-01T000000Z.zip.partial"), "half", Ct);
        await a.CrashAsync();

        await using (var restarted = await a.RestartAsync())
        {
            Assert.Equal(Path.GetFileName(path), (await restarted.FinishAsync()).Export?.FileName);
            Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
        }

        var info = JsonNode.Parse(await File.ReadAllTextAsync(path + ".json", Ct))!.AsObject();
        info["Expires"] = DateTimeOffset.UtcNow.AddMinutes(-1);
        await File.WriteAllTextAsync(path + ".json", info.ToJsonString(), Ct);
        await using var later = await a.RestartAsync();
        Assert.Null((await later.FinishAsync()).Export);
        AssertNoExportFiles(a);
    }

    [Fact]
    public async Task Exports_and_uploads_expire_while_kenny_runs()
    {
        var clock = new ShiftedTime();
        await using var a = await TransferInstance.CreateAsync(time: clock);
        var archive = await a.ExportAsync();
        Assert.NotNull((await a.UploadAsync(archive)).Summary);
        clock.Shift = TimeSpan.FromHours(71);
        await a.Transfer.ExpireNowAsync(Ct);
        Assert.NotNull((await a.FinishAsync()).Export);

        clock.Shift = TimeSpan.FromHours(73);
        Assert.Null(await a.Transfer.OpenExportAsync(a.Admin, (await a.FinishAsync()).Export!.Id, Ct));
        await a.Transfer.ExpireNowAsync(Ct);

        var status = await a.FinishAsync();
        Assert.Equal((null, null, null), (status.Export, status.Upload, status.Summary));
        AssertNoExportFiles(a);
        Assert.Empty(Directory.GetFiles(Path.Combine(a.Folder, "transfer", "upload")));
    }

    [Fact]
    public async Task Only_current_administrators_may_use_any_part()
    {
        await using var a = await TransferInstance.CreateAsync();
        var archive = await a.ExportAsync();
        var export = (await a.FinishAsync()).Export!;
        var accounts = a.Get<AccountService>();
        var member = (await accounts.CreateAsync("member", null, TransferInstance.Password, isAdmin: false, a.Admin.Id, Ct)).Account!;
        // A forged role and an outdated session are worth nothing: the account in the database decides.
        SignedInUser?[] strangers = [null, member, member with { IsAdmin = true }, a.Admin with { SecurityStamp = "old" }];

        foreach (var caller in strangers)
        {
            Assert.Null(await a.Transfer.GetAsync(caller, Ct));
            Assert.Null(await a.Transfer.OpenExportAsync(caller, export.Id, Ct));
            Assert.Equal(new(null), await a.Transfer.BeginUploadAsync(caller, "a.zip", 10, 1, Ct));
            Assert.Equal(TransferCommandResult.Refused, await a.Transfer.StartExportAsync(caller, Ct));
            Assert.Equal(TransferCommandResult.Refused, await a.Transfer.DeleteExportAsync(caller, Ct));
            Assert.Equal(TransferCommandResult.Refused, await a.Transfer.CancelAsync(caller, Ct));
            Assert.Equal(TransferCommandResult.Refused, await a.Transfer.CheckAsync(caller, Ct));
            Assert.Equal(TransferCommandResult.Refused, await a.Transfer.DiscardUploadAsync(caller, Ct));
        }
        var summary = (await a.UploadAsync(archive)).Summary!;
        foreach (var caller in strangers)
        {
            Assert.Equal(new(null), await a.Transfer.AppendAsync(caller, (await a.FinishAsync()).Upload!.Id, 0, Stream.Null, Ct));
            Assert.Equal(TransferCommandResult.Refused, await a.Transfer.RestoreAsync(caller, summary.Fingerprint, Ct));
        }
        Assert.Null(await a.Transfer.OpenExportAsync(a.Admin, Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task More_entries_than_a_plain_zip_can_hold_are_written_and_read()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "many.zip");
        const int files = 70_000; // Above 65,535, so the archive needs ZIP64.
        await using (var writer = await ArchiveWriter.CreateAsync(path, DateTimeOffset.UtcNow, Ct))
        {
            var data = new List<DataFile>();
            foreach (var name in DataFiles.All)
                data.Add(await writer.WriteRecordsAsync(name, AsyncEnumerable.Empty<NameRecord>(), CompressionLevel.Fastest, Ct));
            for (var i = 0; i < files; i++)
                await writer.WriteFileAsync($"extra/{i}.txt", CompressionLevel.NoCompression, s => s.WriteAsync("x"u8.ToArray(), Ct).AsTask(), Ct);
            var none = new FileTotals { Files = 0, Bytes = 0 };
            await writer.CompleteAsync(checksums => new Manifest
            {
                Format = ArchiveFormat.Name,
                FormatVersion = 1,
                ExportId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
                Source = new() { Name = "Kenny", Version = "test" },
                Compatibility = new() { MinimumReaderVersion = 1, RequiredCapabilities = [] },
                Encrypted = false,
                Data = data,
                Originals = none,
                Derivatives = none,
                JobFiles = none,
                EmbeddingModels = [],
                Checksums = checksums,
                Excluded = [],
            }, Ct);
        }

        await using var reader = await ArchiveReader.OpenAsync(path, new TransferOptions(), Ct);

        Assert.Equal(files + DataFiles.All.Count, reader.Files.Count());
        await reader.ReadFileAsync($"extra/{files - 1}.txt", s => s.CopyToAsync(Stream.Null, Ct), Ct);
    }

    static async Task<TransferInstance> SeededAsync()
    {
        var instance = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(instance);
        return instance;
    }

    static void AssertNoExportFiles(TransferInstance instance)
    {
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(instance.Folder, "transfer", "exports")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(instance.Folder, "transfer", "work")));
    }

    /// <summary>The real clock, moved forward by a test.</summary>
    sealed class ShiftedTime : TimeProvider
    {
        public TimeSpan Shift { get; set; }
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Shift;
    }
}
