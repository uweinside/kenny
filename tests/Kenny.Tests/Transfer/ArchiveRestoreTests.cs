using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Research;
using Kenny.Core.Tags;
using Kenny.Core.Transfer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Transfer;

/// <summary>Whatever interrupts a restore, the instance is either complete or as fresh as before, and can try again.</summary>
public sealed class ArchiveRestoreTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(TransferPhase.RestoringFiles)]
    [InlineData(TransferPhase.RestoringRecords)]
    [InlineData(TransferPhase.Finishing)]
    public async Task A_killed_restore_is_cleaned_up_at_the_next_start_and_can_be_repeated(TransferPhase phase)
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;

        // Called without the service, nobody cleans up after the exception, as in a process that was killed.
        await Assert.ThrowsAsync<KilledException>(() => b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint,
            TransferInstance.AdminName, progress => _ = progress.Phase == phase ? throw new KilledException() : 0, Ct));
        Assert.NotEmpty(b.ReadFiles());
        await b.CrashAsync();

        await using var restarted = await b.RestartAsync();
        var status = await restarted.FinishAsync();
        Assert.Equal(TransferProblem.Interrupted, status.ImportFailure?.Problem);
        Assert.Null(status.Restored);
        await AssertFreshAsync(restarted);

        // The upload is still there; only the check has to run again.
        Assert.True(status.Upload!.IsComplete);
        Assert.Equal(TransferCommandResult.Accepted, await restarted.Transfer.CheckAsync(restarted.Admin, Ct));
        summary = (await restarted.FinishAsync()).Summary!;
        Assert.Equal(TransferCommandResult.Accepted, await restarted.Transfer.RestoreAsync(restarted.Admin, summary.Fingerprint, Ct));
        status = await restarted.FinishAsync();
        Assert.Null(status.ImportFailure);
        Assert.Equal(4, status.Restored!.Documents);
        Assert.Null(status.Upload);
        await using var db = restarted.Open();
        Assert.Equal(0, await db.PendingRemovals.CountAsync(Ct));
        Assert.Equal(4, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task A_cancelled_restore_leaves_a_fresh_instance_and_the_checked_archive()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        var free = b.Space.FreeSpace;
        b.Space.FreeSpace = path =>
        {
            b.Transfer.CancelAsync(b.Admin, Ct).GetAwaiter().GetResult();
            return free(path);
        };

        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);
        var status = await b.FinishAsync();

        Assert.Equal((null, null), (status.ImportFailure, status.Restored));
        await AssertFreshAsync(b);
        b.Space.FreeSpace = free;
        Assert.Equal(TransferCommandResult.Accepted, await b.Transfer.RestoreAsync(b.Admin, status.Summary!.Fingerprint, Ct));
        Assert.Equal(4, (await b.FinishAsync()).Restored?.Documents);
    }

    [Fact]
    public async Task Something_added_during_the_restore_wins_and_stays()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        var added = false;

        var error = await Assert.ThrowsAsync<TransferException>(() => b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint,
            TransferInstance.AdminName, progress =>
            {
                if (progress.Phase != TransferPhase.RestoringRecords || added)
                    return;
                added = true;
                using var db = b.Open();
                db.Jobs.Add(new Job { Id = JobFolders.NewId(), User = "tester", Scanner = "Flur", Preset = "simplex" });
                db.SaveChanges();
            }, Ct));
        await b.Get<InstanceRestorer>().CleanUpAsync(Ct);

        Assert.Equal(TransferProblem.ChangedMeanwhile, error.Failure.Problem);
        Assert.Empty(b.ReadFiles());
        await using var after = b.Open();
        Assert.Equal((1, 0), (await after.Jobs.CountAsync(Ct), await after.Documents.CountAsync(Ct)));
    }

    /// <summary>The restore replaces the tags a new Kenny starts with, after it checked that nobody changed them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tag_saved_right_before_the_tags_are_replaced_is_never_lost_silently(bool existing)
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        var tags = b.Get<TagStore>();
        var old = existing ? (await tags.ListAsync(Ct))[0] : null;
        var definition = (old?.Definition ?? new TagDefinition("Synthetic")) with { Rule = "Saved during the restore." };
        Task<TagSaveResult>? saving = null;
        b.Commands.Before("DELETE FROM document_tags", async () =>
        {
            saving = tags.SaveAsync(new TagDraft(old?.Id, old?.Snapshot, definition), Ct);
            await Task.WhenAny(saving, Task.Delay(TimeSpan.FromSeconds(2), Ct));
        });

        await b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint, TransferInstance.AdminName, _ => { }, Ct);
        var saved = await saving!;

        // A new tag is added once the restore is done; an edit is refused, because its tag has given way to the archive's.
        Assert.Equal(!existing, saved.Saved);
        Assert.Equal(!existing, (await tags.ListAsync(Ct)).Any(t => t.Definition.Rule == definition.Rule));
    }

    [Fact]
    public async Task An_instance_with_content_is_refused_and_keeps_it()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        await using (var db = b.Open())
        {
            db.Add(new Correspondent { Name = "Schon da" });
            var tag = await db.Set<DocumentTag>().OrderBy(t => t.Id).FirstAsync(Ct);
            tag.Rule += " angepasst";
            await db.SaveChangesAsync(Ct);
        }

        // Even with a check from before the change.
        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);
        Assert.Equal(TransferProblem.NotEmpty, (await b.FinishAsync()).ImportFailure?.Problem);

        await b.Transfer.CheckAsync(b.Admin, Ct);
        summary = (await b.FinishAsync()).Summary!;
        Assert.Equal([new(RestoreBlockerKind.Correspondents, 1), new(RestoreBlockerKind.Tags, 1)], summary.Blockers);
        Assert.Equal(TransferCommandResult.Refused, await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct));
        await using var after = b.Open();
        Assert.Equal("Schon da", (await after.Set<Correspondent>().SingleAsync(Ct)).Name);
        Assert.Empty(b.ReadFiles());
    }

    [Fact]
    public async Task A_restored_instance_refuses_a_second_restore()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        await b.ImportAsync(archive);

        var status = await b.UploadAsync(archive);

        Assert.Contains(new RestoreBlocker(RestoreBlockerKind.Documents, 4), status.Summary!.Blockers);
        Assert.NotNull(status.Restored);
    }

    [Fact]
    public async Task Another_archive_than_the_checked_one_is_refused()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        var file = await ArchiveFile.ReadAsync(archive);
        file.EditRecord(Core.Transfer.V1.DataFiles.Documents, 0, d => d["title"] = "Ausgetauscht");
        file.Seal().Write(b.Get<ArchiveUpload>().ArchivePath);

        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);

        Assert.Equal(TransferProblem.ArchiveChanged, (await b.FinishAsync()).ImportFailure?.Problem);
        await AssertFreshAsync(b);
    }

    [Fact]
    public async Task A_lost_confirmation_of_the_commit_does_not_undo_the_restore()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        b.Commits.Armed = true;

        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);
        var status = await b.FinishAsync();

        Assert.False(b.Commits.Armed);
        Assert.Null(status.ImportFailure);
        Assert.Equal(b.ReadFiles().Count, status.Restored?.Files);
        Assert.Null(status.Upload);
        // The restored settings are in effect all the same.
        Assert.Equal("yyyy-MM-dd", b.Get<IOptionsMonitor<KennyOptions>>().CurrentValue.Display.DateFormat);
    }

    [Fact]
    public async Task An_earlier_restore_of_the_same_archive_does_not_hide_a_failure()
    {
        await using var a = await TransferInstance.CreateAsync();
        var archive = await a.ExportAsync();
        await using var b = await TransferInstance.CreateAsync();
        // An archive without documents leaves the instance empty, as deleting everything would.
        await b.ImportAsync(archive);
        var summary = (await b.UploadAsync(archive)).Summary!;
        Assert.Empty(summary.Blockers);
        b.Space.FreeSpace = _ => 0;

        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);

        var status = await b.FinishAsync();
        Assert.Equal(TransferProblem.NotEnoughSpace, status.ImportFailure?.Problem);
        Assert.NotNull(status.Upload);
    }

    /// <summary>The rows go into one transaction that takes minutes, and what it changes is locked until it ends.</summary>
    [Fact]
    public async Task People_can_sign_in_and_look_around_while_the_rows_are_written()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        await b.Get<ResearchWorkspaceService>().GetAsync(b.Admin, Ct);
        var summary = (await b.UploadAsync(archive)).Summary!;
        SignedInUser? signedIn = null;
        ResearchWorkspaceSnapshot? research = null;

        await b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint, TransferInstance.AdminName, progress =>
        {
            if (progress.Phase != TransferPhase.Finishing)
                return;
            signedIn = b.Get<AccountService>().VerifyAsync(TransferInstance.AdminName, TransferInstance.Password, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct).GetAwaiter().GetResult();
            research = b.Get<ResearchWorkspaceService>().SaveAsync(new(), b.Admin, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct).GetAwaiter().GetResult();
        }, Ct);

        Assert.NotNull(signedIn);
        Assert.NotNull(research);
        await using var db = b.Open();
        Assert.Contains("Größe", (await db.ResearchWorkspaces.SingleAsync(Ct)).StateJson, StringComparison.Ordinal);
        Assert.Equal("Flur", (await db.Accounts.SingleAsync(x => x.Id == b.Admin.Id, Ct)).LastScanner);
    }

    [Fact]
    public async Task Two_names_for_the_same_file_restore_it_once()
    {
        using var folder = new TempFolder();
        var file = await ArchiveFile.ReadAsync(await ExportedAsync(folder));
        var pdf = file.Names.First(n => n.StartsWith(ArchiveFormat.Originals, StringComparison.Ordinal) && n.EndsWith(".pdf", StringComparison.Ordinal));
        file[Path.ChangeExtension(pdf, ".bin")] = file[pdf];
        await using var b = await TransferInstance.CreateAsync();

        await b.ImportAsync(file.Seal().Write(Path.Combine(folder.Path, "twice.zip")));

        await using var db = b.Open();
        Assert.Equal(4, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task A_volume_for_the_jobs_needs_room_too()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        b.Space.FreeSpace = path => path.EndsWith("jobs", StringComparison.Ordinal) ? TransferFolder.Reserve : 1L << 40;

        var blocker = Assert.Single((await b.UploadAsync(archive)).Summary!.Blockers);

        Assert.Equal(RestoreBlockerKind.NotEnoughSpace, blocker.Kind);
    }

    /// <summary>The answer to the last piece got lost, so the browser asks where to continue.</summary>
    [Fact]
    public async Task Asking_again_for_a_finished_upload_says_so_while_the_check_runs()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var bytes = new FileInfo(archive).Length;
        var upload = (await b.Transfer.BeginUploadAsync(b.Admin, "a.zip", bytes, 1, Ct)).Upload!;
        UploadResult? again = null, other = null;
        var free = b.Space.FreeSpace;
        b.Space.FreeSpace = path =>
        {
            again ??= b.Transfer.BeginUploadAsync(b.Admin, "a.zip", bytes, 1, Ct).GetAwaiter().GetResult();
            other ??= b.Transfer.BeginUploadAsync(b.Admin, "b.zip", bytes, 1, Ct).GetAwaiter().GetResult();
            return free(path);
        };
        await using (var file = File.OpenRead(archive))
            await b.Transfer.AppendAsync(b.Admin, upload.Id, 0, file, Ct);
        Assert.NotNull((await b.FinishAsync()).Summary);

        Assert.Equal((upload.Id, true), (again?.Upload?.Id, again?.Upload?.IsComplete));
        Assert.Equal(TransferProblem.Busy, other?.Failure?.Problem);
    }

    [Fact]
    public async Task Cleaning_up_keeps_files_that_were_there_before()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        using var original = new MemoryStream("synthetic invoice original"u8.ToArray());
        var sha256 = await b.Blobs.StoreOriginalAsync(original, Ct);
        var summary = (await b.UploadAsync(archive)).Summary!;

        await Assert.ThrowsAsync<KilledException>(() => b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint,
            TransferInstance.AdminName, progress => _ = progress.Phase == TransferPhase.Finishing ? throw new KilledException() : 0, Ct));
        await b.Get<InstanceRestorer>().CleanUpAsync(Ct);

        Assert.Equal([$"archive/originals/{sha256}"], b.ReadFiles().Keys);
    }

    [Fact]
    public async Task A_job_folder_that_is_already_here_is_neither_overwritten_nor_deleted()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        // As when only the database was replaced.
        b.Jobs.Create(SyntheticArchive.ReviewJob);
        await b.Jobs.WritePageAsync(SyntheticArchive.ReviewJob, 1, [7], "image/jpeg", Ct);
        var before = b.ReadFiles();

        await b.Transfer.RestoreAsync(b.Admin, summary.Fingerprint, Ct);
        Assert.Equal(new(TransferProblem.NotEmpty, "JobFiles: 1"), (await b.FinishAsync()).ImportFailure);
        await b.Transfer.CheckAsync(b.Admin, Ct);
        Assert.Equal([new(RestoreBlockerKind.JobFiles, 1)], (await b.FinishAsync()).Summary!.Blockers);

        Assert.Equal(before, b.ReadFiles());
    }

    [Fact]
    public async Task Garbage_collection_waits_while_files_without_rows_are_there()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        TrashCollectionStatus? collected = null;

        await b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint, TransferInstance.AdminName, progress =>
        {
            if (progress.Phase == TransferPhase.RestoringRecords)
                collected ??= b.Get<TrashCollector>().RunAsync(b.Admin, TrashCollector.Confirmation, 0, null, Ct).GetAwaiter().GetResult().Status;
        }, Ct);

        Assert.Equal(TrashCollectionStatus.Busy, collected);
    }

    /// <summary>
    /// The restore locks the embeddings table for as long as it rebuilds the vector index. The background indexer once
    /// waited for that lock until its query timed out, which stopped Kenny.
    /// </summary>
    [Fact]
    public async Task Background_work_waits_until_the_restored_rows_are_committed_while_people_continue()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        await using var b = await TransferInstance.CreateAsync();
        var summary = (await b.UploadAsync(archive)).Summary!;
        var gate = b.Get<OperationGate>();
        Task<OperationGate.BackgroundLease>? background = null;
        var startedDuringRestore = true;

        await b.Get<InstanceRestorer>().RestoreAsync(b.Get<ArchiveUpload>().ArchivePath, summary.Fingerprint, TransferInstance.AdminName, progress =>
        {
            // By now the index is rebuilt and the commit is next.
            if (progress.Phase != TransferPhase.Finishing)
                return;
            background = gate.EnterBackgroundAsync(Ct).AsTask();
            startedDuringRestore = background.IsCompleted;
            using var person = gate.TryEnter();
            Assert.NotNull(person);
        }, Ct);

        Assert.False(startedDuringRestore);
        using var lease = await background!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    /// <summary>While the vector index is rebuilt, nobody can read the vectors.</summary>
    [Fact]
    public async Task People_can_search_by_words_while_the_vectors_are_locked()
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        await using var db = a.Open();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE document_embeddings IN ACCESS EXCLUSIVE MODE", Ct);
        using var pause = await a.Get<OperationGate>().PauseBackgroundAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);

        var hits = await a.Get<DocumentSearch>().SearchAsync(new() { Text = SyntheticArchive.UniqueWord }, a.Admin, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(SyntheticArchive.Invoice, Assert.Single(hits).DocumentId);
    }

    [Fact]
    public async Task An_upload_is_not_replaced_once_its_last_piece_started_the_check()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        var bytes = await File.ReadAllBytesAsync(archive, Ct);
        await using var b = await TransferInstance.CreateAsync();
        var upload = (await b.Transfer.BeginUploadAsync(b.Admin, "a.zip", bytes.Length, 1, Ct)).Upload!;
        await using var piece = new WaitingStream(bytes);

        var last = b.Transfer.AppendAsync(b.Admin, upload.Id, 0, piece, Ct);
        await piece.Reading.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // Another administrator, while the last piece is still arriving. The check holds the gate until this is answered.
        var discarded = b.Transfer.DiscardUploadAsync(b.Admin, Ct);
        var free = b.Space.FreeSpace;
        b.Space.FreeSpace = path =>
        {
            discarded.Wait(TimeSpan.FromSeconds(10), Ct);
            return free(path);
        };
        // Without waiting for the piece, it would be done long before this.
        await Task.WhenAny(discarded, Task.Delay(TimeSpan.FromSeconds(1), Ct));
        piece.Continue();

        Assert.True((await last).Upload!.IsComplete);
        Assert.Equal(TransferCommandResult.Busy, await discarded);
        Assert.Equal(4, (await b.FinishAsync()).Summary?.Documents);
    }

    [Fact]
    public async Task An_upload_survives_a_stop_and_a_failed_write_at_its_worst_moment()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        var bytes = await File.ReadAllBytesAsync(archive, Ct);
        await using var b = await TransferInstance.CreateAsync();
        var upload = (await b.Transfer.BeginUploadAsync(b.Admin, "a.zip", bytes.Length, 1, Ct)).Upload!;
        using (var first = new MemoryStream(bytes, 0, 3000))
            await b.Transfer.AppendAsync(b.Admin, upload.Id, 0, first, Ct);
        // A write that failed left bytes that nobody confirmed.
        var partial = Path.Combine(b.Space.Upload, "archive.part");
        await File.AppendAllTextAsync(partial, "not confirmed", Ct);
        using (var second = new MemoryStream(bytes, 3000, 2000))
            Assert.Equal(5000, (await b.Transfer.AppendAsync(b.Admin, upload.Id, 3000, second, Ct)).Upload!.Received);
        Assert.Equal(bytes[..5000], await File.ReadAllBytesAsync(partial, Ct));
        // Everything has arrived, and Kenny stops before it says so.
        await File.WriteAllBytesAsync(partial, bytes, Ct);
        await b.CrashAsync();

        await using var restarted = await b.RestartAsync();

        Assert.True((await restarted.Transfer.GetAsync(restarted.Admin, Ct))!.Upload!.IsComplete);
        Assert.Equal(TransferCommandResult.Accepted, await restarted.Transfer.CheckAsync(restarted.Admin, Ct));
        Assert.Equal(4, (await restarted.FinishAsync()).Summary?.Documents);
    }

    [Fact]
    public async Task An_upload_continues_after_a_break_and_a_restart()
    {
        using var folder = new TempFolder();
        var archive = await ExportedAsync(folder);
        var bytes = await File.ReadAllBytesAsync(archive, Ct);
        await using var b = await TransferInstance.CreateAsync();
        var upload = (await b.Transfer.BeginUploadAsync(b.Admin, @"C:\Users\me\export.zip", bytes.Length, 5, Ct)).Upload;
        Assert.Equal("export.zip", upload!.FileName);

        await Assert.ThrowsAsync<IOException>(() => b.Transfer.AppendAsync(b.Admin, upload.Id, 0, new BreakingStream(bytes, 3000), Ct));
        // A repeated or skipped piece changes nothing; the answer says where to continue.
        using (var repeated = new MemoryStream(bytes))
            Assert.Equal(3000, (await b.Transfer.AppendAsync(b.Admin, upload.Id, 0, repeated, Ct)).Upload!.Received);
        Assert.Equal(new(null), await b.Transfer.AppendAsync(b.Admin, Guid.NewGuid(), 3000, Stream.Null, Ct));
        await b.CrashAsync();

        await using var restarted = await b.RestartAsync();
        var continued = (await restarted.Transfer.BeginUploadAsync(restarted.Admin, "export.zip", bytes.Length, 5, Ct)).Upload;
        Assert.Equal((upload.Id, 3000), (continued!.Id, continued.Received));
        using (var rest = new MemoryStream(bytes, 3000, bytes.Length - 3000))
            Assert.True((await restarted.Transfer.AppendAsync(restarted.Admin, upload.Id, 3000, rest, Ct)).Upload!.IsComplete);
        Assert.Equal(4, (await restarted.FinishAsync()).Summary?.Documents);

        // Another file takes its place.
        var other = (await restarted.Transfer.BeginUploadAsync(restarted.Admin, "other.zip", 100, 6, Ct)).Upload;
        Assert.Equal(0, other!.Received);
        Assert.Null((await restarted.FinishAsync()).Summary);
        using var tooMuch = new MemoryStream(new byte[101]);
        Assert.Equal(TransferProblem.TooLarge, (await restarted.Transfer.AppendAsync(restarted.Admin, other.Id, 0, tooMuch, Ct)).Failure?.Problem);
    }

    [Fact]
    public async Task An_upload_that_does_not_fit_is_refused_at_once()
    {
        await using var b = await TransferInstance.CreateAsync(o => o.Transfer.MaxArchiveGb = 1);
        b.Space.FreeSpace = _ => TransferFolder.Reserve + 1000;

        Assert.Equal(TransferProblem.NotEnoughSpace, (await b.Transfer.BeginUploadAsync(b.Admin, "a.zip", 1001, 1, Ct)).Failure?.Problem);
        Assert.Equal(TransferProblem.TooLarge, (await b.Transfer.BeginUploadAsync(b.Admin, "a.zip", (1L << 30) + 1, 1, Ct)).Failure?.Problem);
    }

    static async Task<string> ExportedAsync(TempFolder folder)
    {
        await using var a = await TransferInstance.CreateAsync();
        await SyntheticArchive.SeedAsync(a);
        var copy = Path.Combine(folder.Path, "archive.zip");
        File.Copy(await a.ExportAsync(), copy);
        return copy;
    }

    static async Task AssertFreshAsync(TransferInstance instance)
    {
        Assert.Empty(instance.ReadFiles());
        await using var db = instance.Open();
        Assert.Empty(await InstanceState.FindContentAsync(db, Ct));
        Assert.Equal(0, await db.PendingRemovals.CountAsync(Ct));
        Assert.Equal(1, await db.Accounts.CountAsync(Ct));
        Assert.False((await instance.Get<InstanceRestorer>().ReadMarkerAsync(Ct)).Interrupted);
    }

    sealed class KilledException : Exception;

    /// <summary>A piece whose end takes a while to arrive.</summary>
    sealed class WaitingStream(byte[] content) : MemoryStream(content)
    {
        readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reading => _reading.Task;
        public void Continue() => _continue.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult();
            await _continue.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    /// <summary>A connection that drops after some bytes.</summary>
    sealed class BreakingStream(byte[] content, int limit) : MemoryStream(content, 0, limit)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            await base.ReadAsync(buffer, cancellationToken) is > 0 and var read ? read : throw new IOException("The connection broke.");
    }
}
