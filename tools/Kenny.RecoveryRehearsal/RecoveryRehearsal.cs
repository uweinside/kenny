using System.Security.Cryptography;
using System.Text.Json;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kenny.RecoveryRehearsal;

/// <summary>Seeds and verifies a complete synthetic database, job-folder and archive recovery set.</summary>
public sealed class RecoveryRehearsal
{
    const string ReviewJobId = "8d9b5f9c0a5542adbbf0d1e4a73b6c21";
    const string DoneJobId = "45d4b63b19a64f2f9cb7a20c6f0b8e13";
    const string ManifestName = "recovery-manifest.json";
    const string SearchText = "recovery marker";
    static readonly DateTimeOffset Filed = new(2026, 12, 20, 9, 30, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    RecoveryRehearsal()
    {
    }

    /// <summary>Creates the fixture in an empty database and clean data folder.</summary>
    public static async Task<RecoveryManifest> SeedAsync(IDbContextFactory<KennyDb> databases, string dataRoot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(databases);
        var root = RequireClean(Path.GetFullPath(dataRoot));
        var jobsPath = Path.Combine(root, "jobs");
        var archivePath = Path.Combine(root, "archive");
        var folders = Folders(jobsPath);

        await using (var db = await databases.CreateDbContextAsync(cancellationToken))
            await db.Database.MigrateAsync(cancellationToken);
        await using (var db = await databases.CreateDbContextAsync(cancellationToken))
        {
            if (await db.Accounts.AnyAsync(cancellationToken) || await db.Jobs.AnyAsync(cancellationToken)
                || await db.Documents.AnyAsync(cancellationToken))
                throw new RecoveryVerificationException("The rehearsal source database is not empty.");

            var owner = new Account
            {
                Username = "recovery-owner",
                NormalizedUsername = "RECOVERY-OWNER",
                DisplayName = "Recovery owner",
                SecurityStamp = "recovery-synthetic-stamp",
                Created = Filed.AddHours(-2),
                Changed = Filed.AddHours(-2),
            };
            db.Accounts.Add(owner);
            db.Jobs.AddRange(
                new Job
                {
                    Id = ReviewJobId,
                    User = owner.Username,
                    Scanner = "Synthetic",
                    Preset = "synthetic-page",
                    State = JobState.Review,
                    Pages = 1,
                    Created = Filed.AddHours(-1),
                    Updated = Filed.AddMinutes(-30),
                },
                new Job
                {
                    Id = DoneJobId,
                    User = owner.Username,
                    Scanner = "Synthetic",
                    Preset = "synthetic-page",
                    State = JobState.Done,
                    Pages = 1,
                    ReviewedBy = owner.Username,
                    Reviewed = Filed,
                    Created = Filed.AddMinutes(-20),
                    Updated = Filed,
                });
            await db.SaveChangesAsync(cancellationToken);

            folders.EnsureRoot();
            foreach (var jobId in new[] { ReviewJobId, DoneJobId })
                folders.Create(jobId);
            await folders.WritePageAsync(ReviewJobId, 1, "synthetic review page"u8.ToArray(), "image/jpeg", cancellationToken);
            await folders.WriteAsync(DoneJobId, JobFolders.DocumentPdf,
                "synthetic accepted job PDF"u8.ToArray(), cancellationToken);

            var draft = new ReviewDraft
            {
                Revision = 3,
                Title = "Synthetic draft",
                Date = "2026-12-19",
                Correspondent = "Synthetic correspondent",
                DocumentType = "Synthetic type",
                Summary = "Synthetic resumable review draft.",
            };
            draft.Tags.Add("synthetic");
            await folders.WriteAsync(ReviewJobId, JobFolders.ReviewDraft,
                JsonSerializer.SerializeToUtf8Bytes(draft, Json), cancellationToken);

            var blobs = new ArchiveBlobStore(archivePath);
            using var original = new MemoryStream("synthetic recovery original"u8.ToArray());
            using var derivative = new MemoryStream("synthetic recovery archive PDF"u8.ToArray());
            var filing = new DocumentFiling(
                new("synthetic-recovery", "fixture-1", 1),
                owner.Id,
                "Synthetic recovered filing",
                [new(1, 7, [new(PageTextEngine.Embedded, $"A {SearchText} remains retrievable.")])],
                [
                    new(DocumentAssetKind.Original, "application/octet-stream", original, [new(1, 1)]),
                    new(DocumentAssetKind.ArchivePdf, "application/pdf", derivative, [new(1, 1)]),
                ])
            {
                HouseholdVisible = false,
                Summary = "Synthetic recovery summary.",
                DocumentDate = new DateOnly(2026, 12, 19),
                JobIds = [DoneJobId],
            };
            var documentId = await new DocumentWriter(databases, blobs, new FixedTime(Filed)).FileAsync(
                filing, cancellationToken);
            var document = await new DocumentReader(databases).GetAsync(documentId, Session(owner), cancellationToken)
                ?? throw new RecoveryVerificationException("The synthetic document could not be read after filing.");
            var manifest = new RecoveryManifest(owner.Id, owner.Username, owner.SecurityStamp, ReviewJobId, DoneJobId,
                document.Id, SearchText, await HashFilesAsync(root, cancellationToken),
                document.Assets.Select(a => new RecoveryManifest.AssetHash(a.Kind, a.Sha256)).ToList());
            await WriteManifestAsync(root, manifest, cancellationToken);
            return manifest;
        }
    }

    /// <summary>Verifies the restored fixture, failing explicitly on missing or mismatched material.</summary>
    public static async Task<RecoveryManifest> VerifyAsync(IDbContextFactory<KennyDb> databases, string dataRoot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(databases);
        var root = Path.GetFullPath(dataRoot);
        var manifest = await ReadManifestAsync(root, cancellationToken);
        await VerifyFilesAsync(root, manifest, cancellationToken);
        var folders = Folders(Path.Combine(root, "jobs"));
        var draft = await ReadDraftAsync(folders, manifest.ReviewJobId, cancellationToken);
        if (draft is not { Revision: 3, Title: "Synthetic draft" }
            || draft.Tags is not ["synthetic"])
            throw new RecoveryVerificationException("The restored review draft does not match the recovery manifest.");

        await using (var db = await databases.CreateDbContextAsync(cancellationToken))
        {
            var owner = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == manifest.OwnerId,
                cancellationToken);
            if (owner is null || owner.Username != manifest.OwnerName || owner.SecurityStamp != manifest.SecurityStamp
                || owner.Disabled)
                throw new RecoveryVerificationException("The restored account does not match the recovery manifest.");
            var jobs = await db.Jobs.AsNoTracking().Where(j => j.Id == manifest.ReviewJobId || j.Id == manifest.DoneJobId)
                .ToListAsync(cancellationToken);
            var review = jobs.SingleOrDefault(j => j.Id == manifest.ReviewJobId);
            var done = jobs.SingleOrDefault(j => j.Id == manifest.DoneJobId);
            if (review is not { State: JobState.Review, Pages: 1 } ||
                done is not { State: JobState.Done, ReviewedBy: not null, Reviewed: not null })
                throw new RecoveryVerificationException("The restored job rows do not match the recovery manifest.");
        }

        var store = new JobStore(databases, new JobEvents(), TimeProvider.System);
        var inbox = await new JobInbox(store).GetAsync(cancellationToken);
        if (inbox.Ready.All(j => j.Id != manifest.ReviewJobId)
            || inbox.History.All(j => j.Id != manifest.DoneJobId))
            throw new RecoveryVerificationException("The restored draft or accepted history is not available.");

        var session = new SignedInUser(manifest.OwnerId, manifest.OwnerName, "Recovery owner", false, manifest.SecurityStamp);
        var reader = new DocumentReader(databases);
        var document = await reader.GetAsync(manifest.DocumentId, session, cancellationToken)
            ?? throw new RecoveryVerificationException("The restored archive document is not retrievable.");
        if (document.Title != "Synthetic recovered filing" || document.Source.Part != 1
            || document.Pages is not [{ SourceNumber: 7, Texts.Count: 1 }]
            || document.JobIds is not [var linkedJob] || linkedJob != manifest.DoneJobId
            || document.Assets.Count != manifest.Assets.Count)
            throw new RecoveryVerificationException("The restored archive document does not match the recovery manifest.");

        var assets = document.Assets.OrderBy(a => a.Kind).ToList();
        var expectedAssets = manifest.Assets.OrderBy(a => a.Kind).ToList();
        if (!assets.Zip(expectedAssets).All(pair => pair.First.Kind == pair.Second.Kind
                && pair.First.Sha256 == pair.Second.Sha256))
            throw new RecoveryVerificationException("The restored archive asset references do not match the recovery manifest.");
        await VerifyArchiveAssetsAsync(Path.Combine(root, "archive"), assets, cancellationToken);

        var hits = await new DocumentSearch(databases).SearchAsync(
            new DocumentSearchRequest { Text = manifest.SearchText }, session, cancellationToken);
        if (hits is not [{ DocumentId: var hitId }] || hitId != document.Id)
            throw new RecoveryVerificationException("The restored archive document is not searchable.");
        return manifest;
    }

    static JobFolders Folders(string root) => new(Options.Create(new KennyOptions { Jobs = new JobsOptions { Folder = root } }));

    static SignedInUser Session(Account owner) =>
        new(owner.Id, owner.Username, owner.DisplayName, owner.IsAdmin, owner.SecurityStamp);

    static string RequireClean(string root)
    {
        if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new RecoveryVerificationException("The rehearsal source data folder cannot be a link.");
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new RecoveryVerificationException("The rehearsal source data folder is not clean.");
        Directory.CreateDirectory(root);
        return root;
    }

    static async Task<IReadOnlyList<RecoveryManifest.FileHash>> HashFilesAsync(string root,
        CancellationToken cancellationToken)
    {
        var files = new List<RecoveryManifest.FileHash>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Where(path => path != Path.Combine(root, ManifestName))
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            await using var stream = File.OpenRead(path);
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            files.Add(new(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), hash));
        }
        return files;
    }

    static async Task WriteManifestAsync(string root, RecoveryManifest manifest, CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, ManifestName);
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), cancellationToken);
    }

    static async Task<RecoveryManifest> ReadManifestAsync(string root, CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, ManifestName);
        if (!File.Exists(path))
            throw new RecoveryVerificationException($"Missing recovery file: {ManifestName}.");
        RequireRegularFile(path, ManifestName);
        try
        {
            return JsonSerializer.Deserialize<RecoveryManifest>(
                await File.ReadAllBytesAsync(path, cancellationToken), Json)
                ?? throw new RecoveryVerificationException("The recovery manifest is empty.");
        }
        catch (JsonException e)
        {
            throw new RecoveryVerificationException("The recovery manifest is invalid.", e);
        }
    }

    static async Task VerifyFilesAsync(string root, RecoveryManifest manifest, CancellationToken cancellationToken)
    {
        foreach (var expected in manifest.Files)
        {
            var path = Resolve(root, expected.Path);
            if (!File.Exists(path))
                throw new RecoveryVerificationException($"Missing recovery file: {expected.Path}.");
            RequireRegularFile(path, expected.Path);
            await using var stream = File.OpenRead(path);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            if (actual != expected.Sha256)
                throw new RecoveryVerificationException($"Recovery file hash mismatch: {expected.Path}.");
        }
    }

    static string Resolve(string root, string relative)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(fullRoot, comparison))
            throw new RecoveryVerificationException($"Unsafe recovery manifest path: {relative}.");
        return path;
    }

    static void RequireRegularFile(string path, string name)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new RecoveryVerificationException($"Recovery file is not regular: {name}.");
    }

    static async Task<ReviewDraft> ReadDraftAsync(JobFolders folders, string jobId, CancellationToken cancellationToken)
    {
        if (!folders.Exists(jobId, JobFolders.ReviewDraft))
            throw new RecoveryVerificationException($"Missing recovery file: jobs/{jobId}/{JobFolders.ReviewDraft}.");
        var json = await folders.ReadTextAsync(jobId, JobFolders.ReviewDraft, cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<ReviewDraft>(json!, Json)
                ?? throw new RecoveryVerificationException("The restored review draft is empty.");
        }
        catch (JsonException e)
        {
            throw new RecoveryVerificationException("The restored review draft is invalid.", e);
        }
    }

    static async Task VerifyArchiveAssetsAsync(string archiveRoot, IReadOnlyList<DocumentDetails.Asset> assets,
        CancellationToken cancellationToken)
    {
        var store = new ArchiveBlobStore(archiveRoot);
        foreach (var asset in assets)
        {
            try
            {
                await using var stream = asset.Kind switch
                {
                    DocumentAssetKind.Original => await store.OpenOriginalAsync(asset.Sha256, cancellationToken),
                    DocumentAssetKind.ArchivePdf or DocumentAssetKind.Preview =>
                        await store.OpenDerivativeAsync(asset.Sha256, cancellationToken),
                    _ => throw new RecoveryVerificationException("The restored document has an unknown asset kind."),
                };
            }
            catch (FileNotFoundException e)
            {
                throw new RecoveryVerificationException(
                    $"Missing recovery archive blob for {asset.Kind}.", e);
            }
            catch (InvalidDataException e)
            {
                throw new RecoveryVerificationException(
                    $"Recovery archive hash mismatch for {asset.Kind}.", e);
            }
        }
    }

    sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }
}
