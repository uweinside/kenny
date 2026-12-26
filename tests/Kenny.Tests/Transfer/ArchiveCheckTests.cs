using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Kenny.Core.Transfer;
using Kenny.Core.Transfer.V1;

namespace Kenny.Tests.Transfer;

/// <summary>An uploaded archive is untrusted: whatever is wrong with it is found before anything changes.</summary>
public sealed class ArchiveCheckTests(ArchiveCheckTests.Instances instances) : IClassFixture<ArchiveCheckTests.Instances>
{
    static readonly string[] s_optional = ["documentDate", "correspondentId", "typeId", "sourceMetadata", "reviewedBy", "reviewedAt", "filedAt"];

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_good_archive_is_described()
    {
        var summary = await CheckAsync(_ => { });

        Assert.Equal((4, 1, 3, 1), (summary.Documents, summary.TrashedDocuments, summary.Pages, summary.Correspondents));
        Assert.Equal((4, 2), (summary.Jobs, summary.OpenJobs));
        Assert.Equal(ArchiveFormat.CurrentVersion, summary.FormatVersion);
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "VERSION")).Trim(), summary.KennyVersion);
        Assert.Empty(summary.Blockers);
        Assert.Equal([new(TransferInstance.AdminName, true, true), new(SyntheticArchive.OtherUser, false, true)], summary.Accounts);
        Assert.DoesNotContain(summary.Warnings, w => w.Kind is ArchiveWarningKind.UnknownContent or ArchiveWarningKind.EmbeddingsRebuilt);
        Assert.True(summary.RequiredBytes > 0);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("files/originals/../../../evil.txt")]
    [InlineData("/etc/evil")]
    [InlineData("C:/evil.txt")]
    [InlineData("files\\originals\\evil.txt")]
    [InlineData("files/jobs/.hidden")]
    [InlineData("data/line\nbreak")]
    [InlineData("MANIFEST.JSON")]
    public Task Unsafe_names_are_refused(string name) =>
        RefusedAsync(TransferProblem.Unsafe, _ => { }, also: zip => Add(zip, name));

    [Fact]
    public Task Links_are_refused() =>
        RefusedAsync(TransferProblem.Unsafe, _ => { }, also: zip => Add(zip, "data/link").ExternalAttributes = unchecked((int)0xA1FF0000));

    [Theory]
    [InlineData(DataFiles.Documents)]
    [InlineData("data/Documents.ndjson")]
    public Task Repeated_names_are_refused(string name) => RefusedAsync(TransferProblem.Unsafe, _ => { }, also: zip => Add(zip, name));

    [Fact]
    public async Task Other_files_are_refused()
    {
        using var folder = new TempFolder();
        var text = Path.Combine(folder.Path, "text.zip");
        await File.WriteAllTextAsync(text, "This is not a ZIP file.", Ct);
        Assert.Equal(TransferProblem.Damaged, (await FailAsync(text)).Problem);

        var zip = Path.Combine(folder.Path, "photos.zip");
        await using (var archive = await ZipFile.OpenAsync(zip, ZipArchiveMode.Create, Ct))
            Add(archive, "photos/dog.jpg");
        Assert.Equal(TransferProblem.NotAnArchive, (await FailAsync(zip)).Problem);
    }

    [Fact]
    public async Task A_truncated_archive_is_refused()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "cut.zip");
        var bytes = await File.ReadAllBytesAsync(instances.Archive, Ct);
        await File.WriteAllBytesAsync(path, bytes[..(bytes.Length * 2 / 3)], Ct);

        Assert.Equal(TransferProblem.Damaged, (await FailAsync(path)).Problem);
    }

    [Theory]
    [InlineData("files/originals/")]
    [InlineData("files/derivatives/")]
    [InlineData("files/jobs/")]
    [InlineData(DataFiles.PageTexts)]
    [InlineData(ArchiveFormat.Readme)]
    public async Task A_changed_byte_is_found_and_named(string prefix)
    {
        var name = "";
        var failure = await RefusedAsync(TransferProblem.Damaged, file =>
        {
            name = file.Names.First(n => n.StartsWith(prefix, StringComparison.Ordinal));
            var bytes = file[name].ToArray();
            bytes[^2] ^= 1;
            file[name] = bytes;
        }, seal: false);

        Assert.Equal(name, failure.Detail);
    }

    [Fact]
    public Task A_file_under_the_name_of_another_is_found_even_with_matching_checksums() => RefusedAsync(TransferProblem.Damaged, file =>
        file[file.Names.First(n => n.StartsWith(ArchiveFormat.Originals, StringComparison.Ordinal))] = "other bytes"u8.ToArray());

    [Theory]
    [InlineData(ArchiveFormat.Checksums)]
    [InlineData(DataFiles.Documents)]
    [InlineData("files/originals/")]
    public Task A_missing_part_is_found(string prefix) => RefusedAsync(TransferProblem.Incomplete, file =>
        file.Remove(file.Names.First(n => n.StartsWith(prefix, StringComparison.Ordinal))), seal: false);

    [Fact]
    public Task A_missing_original_is_found_even_with_matching_checksums() => RefusedAsync(TransferProblem.BrokenReference, file =>
        file.Remove(file.Names.First(n => n.StartsWith(ArchiveFormat.Originals, StringComparison.Ordinal))));

    [Fact]
    public Task A_data_file_left_out_of_the_manifest_is_found() => RefusedAsync(TransferProblem.Incomplete, file =>
        file.EditManifest(m => m["data"]!.AsArray().RemoveAt(3)));

    [Fact]
    public async Task Newer_and_unknown_formats_are_refused_with_what_they_need()
    {
        Assert.Equal("2", (await RefusedAsync(TransferProblem.NewerVersion, f => f.EditManifest(m =>
        {
            m["formatVersion"] = 2;
            m.Remove("data"); // Nothing beyond the envelope may matter.
        }), seal: false)).Detail);
        Assert.Equal("3", (await RefusedAsync(TransferProblem.NewerVersion, f => f.EditManifest(m => m["compatibility"]!["minimumReaderVersion"] = 3))).Detail);
        Assert.Equal("page-regions", (await RefusedAsync(TransferProblem.UnknownCapability,
            f => f.EditManifest(m => m["compatibility"]!["requiredCapabilities"] = new JsonArray("page-regions")))).Detail);
        await RefusedAsync(TransferProblem.UnknownCapability, f => f.EditManifest(m => m["encrypted"] = true));
        await RefusedAsync(TransferProblem.NotAnArchive, f => f.EditManifest(m => m["format"] = "something-else"));
        await RefusedAsync(TransferProblem.InvalidRecord, f => f.EditManifest(m => m.Remove("source")));
    }

    [Fact]
    public async Task Additions_of_a_newer_kenny_are_accepted_and_reported()
    {
        var summary = await CheckAsync(file =>
        {
            file.EditRecord(DataFiles.Documents, 0, d => d["colour"] = "blue");
            file.EditManifest(m => m["note"] = "new");
            file["data/shelves.ndjson"] = "{}\n"u8.ToArray();
            file.EditManifest(m => m["data"]!.AsArray().Add(new JsonObject { ["path"] = "data/shelves.ndjson", ["records"] = 0, ["bytes"] = 0, ["sha256"] = "" }));
            file["files/jobs/" + SyntheticArchive.DoneJob + "/summary.json"] = "{}"u8.ToArray();
            file["extra/notes.txt"] = "hello"u8.ToArray();
        });

        var warning = Assert.Single(summary.Warnings, w => w.Kind == ArchiveWarningKind.UnknownContent);
        Assert.Equal(5, warning.Count);
        Assert.Equal($"{DataFiles.Documents}, data/shelves.ndjson, extra/notes.txt, files/jobs/{SyntheticArchive.DoneJob}/summary.json, {ArchiveFormat.Manifest}", warning.Detail);
        Assert.Equal(4, summary.Documents);
    }

    [Fact]
    public async Task Missing_optional_members_are_accepted() =>
        Assert.Equal(4, (await CheckAsync(file => file.EditRecord(DataFiles.Documents, 0, d =>
        {
            foreach (var name in s_optional)
                d.Remove(name);
        }))).Documents);

    [Fact]
    public async Task An_archive_packed_again_with_folder_entries_is_accepted() =>
        Assert.Equal(4, (await CheckAsync(_ => { }, also: zip =>
        {
            zip.CreateEntry("data/");
            zip.CreateEntry("files/originals/");
        })).Documents);

    public static TheoryData<string, string, string> InvalidRecords => new()
    {
        { DataFiles.Documents, "title", $"\"{new string('x', 129)}\"" },
        { DataFiles.Documents, "title", "\"a\\u0000b\"" },
        { DataFiles.Documents, "title", "null" },
        { DataFiles.Documents, "revision", "0" },
        { DataFiles.Documents, "sourcePart", "0" },
        { DataFiles.Documents, "source", "\" \"" },
        { DataFiles.Documents, "filedAt", "\"yesterday\"" },
        { DataFiles.Documents, "tagIds", "[1, 1]" },
        { DataFiles.Documents, "sourceMetadata", "[]" },
        { DataFiles.Tags, "mode", "\"Automatic\"" },
        { DataFiles.Tags, "mode", "1" },
        { DataFiles.Tags, "id", "2147483647" },
        { DataFiles.Correspondents, "id", "-1" },
        { DataFiles.Jobs, "id", "\"../../etc/passwd\"" },
        { DataFiles.Costs, "microUsd", "-5" },
        { DataFiles.Embeddings, "sourceId", "\"metadata2\"" },
        { DataFiles.Accounts, "username", "\"two words\"" },
        { DataFiles.CorrectionRules, "match", "\"\"" },
        { DataFiles.ResearchWorkspaces, "state", "{\"view\": \"Hologram\"}" },
        { DataFiles.MaintenanceSessions, "items", "[{}]" },
        { DataFiles.PaperlessImportItems, "sourcePart", "0" },
    };

    [Theory]
    [MemberData(nameof(InvalidRecords))]
    public async Task Values_that_kenny_cannot_store_are_refused(string file, string member, string json)
    {
        var failure = await RefusedAsync(TransferProblem.InvalidRecord, f => f.EditRecord(file, 0, r => r[member] = JsonNode.Parse(json)));

        Assert.StartsWith(file, failure.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"id\": 1, \"name\": \"a\"} {}")]
    [InlineData("{\"id\": 1, \"id\": 2, \"name\": \"a\"}")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("null")]
    public Task Lines_that_are_not_one_record_are_refused(string line) =>
        RefusedAsync(TransferProblem.InvalidRecord, f => f.SetLines(DataFiles.Correspondents, [line]));

    public static TheoryData<string, string, string> BrokenReferences => new()
    {
        { DataFiles.Documents, "ownerId", "999" },
        { DataFiles.Documents, "typeId", "999" },
        { DataFiles.Documents, "correspondentId", "999" },
        { DataFiles.Documents, "tagIds", "[999]" },
        { DataFiles.Documents, "jobIds", "[\"0199a000000070008000000000009999\"]" },
        { DataFiles.PageTexts, "pageId", "\"0199a000-0000-7000-8000-000000009999\"" },
        { DataFiles.Embeddings, "documentId", "\"0199a000-0000-7000-8000-000000009999\"" },
        { DataFiles.Costs, "taskId", "999" },
        { DataFiles.PaperlessImportItems, "importId", "\"0199a000-0000-7000-8000-000000009999\"" },
        { DataFiles.ResearchWorkspaces, "accountId", "999" },
        { DataFiles.CorrectionRules, "ownerId", "999" },
    };

    [Theory]
    [MemberData(nameof(BrokenReferences))]
    public async Task References_to_nothing_are_refused(string file, string member, string json)
    {
        var failure = await RefusedAsync(TransferProblem.BrokenReference, f => f.EditRecord(file, 0, r => r[member] = JsonNode.Parse(json)));

        Assert.StartsWith(file, failure.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public Task An_original_cannot_come_from_the_derivatives() => RefusedAsync(TransferProblem.BrokenReference, f =>
        f.EditRecord(DataFiles.Documents, 0, d => d["assets"]![0]!["file"] = f.Names.First(n => n.StartsWith(ArchiveFormat.Derivatives, StringComparison.Ordinal))));

    [Fact]
    public async Task Too_many_files_are_refused_before_they_are_read()
    {
        using var folder = new TempFolder();
        var path = (await ArchiveFile.ReadAsync(instances.Archive)).Write(Path.Combine(folder.Path, "a.zip"));

        var error = await Assert.ThrowsAsync<TransferException>(() => ArchiveReader.OpenAsync(path, new() { MaxFiles = 3 }, Ct));

        Assert.Equal(TransferProblem.TooLarge, error.Failure.Problem);
    }

    [Fact]
    public async Task Tags_cannot_fill_the_memory()
    {
        var failure = await RefusedAsync(TransferProblem.TooLarge, file =>
        {
            var tag = JsonNode.Parse(file.Text(DataFiles.Tags).Split('\n')[0])!.AsObject();
            tag["rule"] = new string('a', 30_000_000);
            file.SetLines(DataFiles.Tags, Enumerable.Range(1, 3).Select(i =>
            {
                tag["id"] = i;
                tag["name"] = $"Tag {i}";
                return tag.ToJsonString();
            }));
        });

        Assert.Equal(DataFiles.Tags, failure.Detail);
    }

    [Fact]
    public async Task Too_many_small_records_are_refused()
    {
        using var folder = new TempFolder();
        var file = await ArchiveFile.ReadAsync(instances.Archive);
        file.SetLines(DataFiles.Correspondents, Enumerable.Range(1, 1_001).Select(i => $$"""{"id":{{i}},"name":"{{i}}"}"""));
        await using var target = await TransferInstance.CreateAsync(o => o.Transfer.MaxFiles = 100);

        var failure = (await target.UploadAsync(file.Seal().Write(Path.Combine(folder.Path, "a.zip")))).ImportFailure;

        Assert.Equal(new(TransferProblem.TooLarge, DataFiles.Correspondents), failure);
    }

    [Fact]
    public async Task An_entry_cannot_expand_beyond_the_limit_or_the_size_it_declares()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "a.zip");
        // A megabyte of zeros stands for a decompression bomb; the directory then claims another size for it.
        var file = await ArchiveFile.ReadAsync(instances.Archive);
        file["extra/zeros.bin"] = new byte[1 << 20];
        file.Seal().Write(path);

        await DeclareAsync(path, 1 << 20, 0xFFFF_FFF0);
        var error = await Assert.ThrowsAsync<TransferException>(() => ArchiveReader.OpenAsync(path, new() { MaxArchiveGb = 1 }, Ct));
        Assert.Equal(TransferProblem.TooLarge, error.Failure.Problem);

        await DeclareAsync(path, 0xFFFF_FFF0, 10);
        Assert.Equal(new(TransferProblem.Damaged, "extra/zeros.bin"), await FailAsync(path));
    }

    [Fact]
    public async Task Vectors_of_another_size_are_left_out_and_reported()
    {
        var summary = await CheckAsync(file =>
        {
            for (var i = 0; i < 7; i++)
                file.EditRecord(DataFiles.Embeddings, i, e => e["vector"] = Convert.ToBase64String(new byte[512 * 4]));
        });

        Assert.Contains(summary.Warnings, w => w is { Kind: ArchiveWarningKind.EmbeddingsRebuilt, Count: 3 });
    }

    [Fact]
    public async Task Documents_that_lack_a_current_vector_are_counted()
    {
        var summary = await CheckAsync(file =>
        {
            var lines = file.Text(DataFiles.Embeddings).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.Contains("/Mistral", StringComparison.Ordinal)).ToList();
            file.SetLines(DataFiles.Embeddings, lines);
            var letter = lines.FindIndex(l => l.Contains(SyntheticArchive.Letter.ToString(), StringComparison.Ordinal) && l.Contains("\"metadata\"", StringComparison.Ordinal));
            file.EditRecord(DataFiles.Embeddings, letter, e => e["documentRevision"] = 99);
        });

        Assert.Contains(summary.Warnings, w => w is { Kind: ArchiveWarningKind.EmbeddingsRebuilt, Count: 2 });
    }

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public async Task A_repeated_vector_is_found_wherever_it_stands(int position)
    {
        var failure = await RefusedAsync(TransferProblem.InvalidRecord, file =>
        {
            var lines = file.Text(DataFiles.Embeddings).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            lines.Insert(position, lines[0]);
            file.SetLines(DataFiles.Embeddings, lines);
        });

        Assert.Equal($"{DataFiles.Embeddings}, record {position + 1}", failure.Detail);
    }

    [Fact]
    public async Task A_record_beyond_the_limit_is_refused_even_when_it_is_complete()
    {
        var failure = await RefusedAsync(TransferProblem.TooLarge, file =>
            file.EditRecord(DataFiles.PageTexts, 0, t => t["text"] = new string('a', ArchiveFormat.MaxRecordBytes)));

        Assert.Equal($"{DataFiles.PageTexts}, record 1", failure.Detail);
    }

    [Fact]
    public async Task Missing_space_is_a_reason_not_to_restore()
    {
        var free = instances.Target.Space.FreeSpace;
        instances.Target.Space.FreeSpace = _ => TransferFolder.Reserve + 1;
        try
        {
            var summary = await CheckAsync(_ => { });
            Assert.Equal(new(RestoreBlockerKind.NotEnoughSpace, summary.RequiredBytes - 1), Assert.Single(summary.Blockers));
        }
        finally
        {
            instances.Target.Space.FreeSpace = free;
        }
    }

    async Task<ArchiveSummary> CheckAsync(Action<ArchiveFile> edit, Action<ZipArchive>? also = null)
    {
        using var folder = new TempFolder();
        var file = await ArchiveFile.ReadAsync(instances.Archive);
        edit(file);
        var path = file.Seal().Write(Path.Combine(folder.Path, "a.zip"), also);
        return await instances.Target.Get<InstanceRestorer>().CheckAsync(path, TransferInstance.AdminName, _ => { }, Ct);
    }

    async Task<TransferFailure> RefusedAsync(TransferProblem problem, Action<ArchiveFile> edit, Action<ZipArchive>? also = null, bool seal = true)
    {
        using var folder = new TempFolder();
        var file = await ArchiveFile.ReadAsync(instances.Archive);
        edit(file);
        if (seal)
            file.Seal();
        var failure = await FailAsync(file.Write(Path.Combine(folder.Path, "a.zip"), also));
        Assert.Equal(problem, failure.Problem);
        return failure;
    }

    async Task<TransferFailure> FailAsync(string path)
    {
        var target = instances.Target;
        var error = await Assert.ThrowsAsync<TransferException>(() =>
            target.Get<InstanceRestorer>().CheckAsync(path, TransferInstance.AdminName, _ => { }, Ct));
        Assert.Empty(target.ReadFiles());
        await using var db = target.Open();
        Assert.Empty(await InstanceState.FindContentAsync(db, Ct));
        return error.Failure;
    }

    static ZipArchiveEntry Add(ZipArchive zip, string name)
    {
        var entry = zip.CreateEntry(name);
        entry.ExternalAttributes = 0;
        using var stream = entry.Open();
        stream.Write("x"u8);
        return entry;
    }

    /// <summary>Rewrites an uncompressed size in the central directory.</summary>
    static async Task DeclareAsync(string path, uint from, uint to)
    {
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        for (var i = 0; i + 46 < bytes.Length; i++)
            if (bytes.AsSpan(i, 4).SequenceEqual("PK\x01\x02"u8) && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i + 24)) == from)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i + 24), to);
        await File.WriteAllBytesAsync(path, bytes, Ct);
    }

    /// <summary>One exported archive and one fresh instance; checking changes neither.</summary>
    public sealed class Instances : IAsyncLifetime
    {
        readonly TempFolder _folder = new();
        TransferInstance? _target;
        internal TransferInstance Target => _target ?? throw new InvalidOperationException("The fixture has not started.");
        public string Archive => Path.Combine(_folder.Path, "archive.zip");

        public async ValueTask InitializeAsync()
        {
            await using (var source = await TransferInstance.CreateAsync())
            {
                await SyntheticArchive.SeedAsync(source);
                File.Copy(await source.ExportAsync(), Archive);
            }
            _target = await TransferInstance.CreateAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_target is not null)
                await _target.DisposeAsync();
            _folder.Dispose();
        }
    }
}
