using System.Security.Cryptography;
using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Kenny.Tests.Data;

public sealed class DocumentWriterTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static ReadOnlySpan<byte> Original => "Synthetic original"u8;
    static ReadOnlySpan<byte> Derivative => "Synthetic archive PDF"u8;

    [Fact]
    public async Task Replays_preserve_the_first_filing_and_identical_bytes_do_not_merge_source_parts()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var owner = await AddOwnerAsync(database);
        var tag = new DocumentTag { Name = "Synthetic tag" };
        var field = new DocumentField { Name = "Synthetic amount", Kind = DocumentFieldKind.Money };
        await using (var db = database.CreateDbContext())
        {
            db.AddRange(tag, field);
            await db.SaveChangesAsync(Ct);
        }

        var time = new FixedTime(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(1)));
        var filedAt = time.GetUtcNow();
        var writer = new DocumentWriter(database, blobs, time);
        using var input = new MemoryStream(Original.ToArray());
        using var pdf = new MemoryStream(Derivative.ToArray());
        var initial = Filing(owner.Id, input);
        var filing = initial with
        {
            Assets = [initial.Assets[0], new(DocumentAssetKind.ArchivePdf, "application/pdf", pdf, [new(1, 2)])],
            TagIds = [tag.Id],
            Fields = [new(field.Id, Number: 12.35m, Currency: "EUR")],
        };
        var id = await writer.FileAsync(filing, Ct);

        time.Now = time.Now.AddMinutes(1);
        Assert.Equal(id, await writer.FileAsync(filing with { Title = "Not an update", Assets = [] }, Ct));
        var reader = new DocumentReader(database);
        var read = Assert.IsType<DocumentDetails>(await reader.GetAsync(id, owner, Ct));
        Assert.Equal(filing.Title, read.Title);
        Assert.Equal(filedAt, read.FiledAt);
        Assert.Equal(tag.Id, Assert.Single(read.Tags).Id);
        Assert.Equal(12.35m, Assert.Single(read.Fields).Number);
        Assert.Empty(read.Pages[0].Texts);
        Assert.Equal(PageTextEngine.Tesseract, Assert.Single(read.Pages[1].Texts).Engine);
        var original = read.Assets.Single(a => a.Kind == DocumentAssetKind.Original);
        Assert.Equal([new(read.Pages[0].Id, 1), new(read.Pages[1].Id, 2)], original.Pages);
        Assert.Equal(Original.ToArray(), await ReadBytesAsync(await blobs.OpenOriginalAsync(original.Sha256, Ct)));
        var derivative = read.Assets.Single(a => a.Kind == DocumentAssetKind.ArchivePdf);
        Assert.Equal(new DocumentDetails.AssetPage(read.Pages[1].Id, 1), Assert.Single(derivative.Pages));
        Assert.Equal(Derivative.ToArray(), await ReadBytesAsync(await blobs.OpenDerivativeAsync(derivative.Sha256, Ct)));

        var ids = new HashSet<Guid> { id };
        foreach (var source in new[]
        {
            filing.Source with { Part = 2 },
            filing.Source with { Namespace = "synthetic-import" },
            filing.Source with { ItemId = "item-2" },
        })
        {
            using var sameBytes = new MemoryStream(Original.ToArray());
            Assert.True(ids.Add(await writer.FileAsync(Filing(owner.Id, sameBytes) with { Source = source }, Ct)));
        }
        await using var verify = database.CreateDbContext();
        Assert.Equal(4, await verify.Documents.CountAsync(Ct));
        Assert.Equal(original.Sha256, Assert.Single(await verify.Set<DocumentAsset>()
            .Where(a => a.Kind == DocumentAssetKind.Original).Select(a => a.Sha256).Distinct().ToListAsync(Ct)));
        Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "originals")));
    }

    [Fact]
    public async Task Concurrent_first_attempts_return_the_same_committed_document()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var owner = await AddOwnerAsync(database);
        var factory = new InterceptedFactory(database.Connection, new ConcurrentSaves());
        var first = new DocumentWriter(factory, blobs, TimeProvider.System);
        var second = new DocumentWriter(factory, new ArchiveBlobStore(folder.Path), TimeProvider.System);
        using var input = new MemoryStream(Original.ToArray());
        using var competingInput = new MemoryStream("Synthetic competing original"u8.ToArray());
        var ids = await Task.WhenAll(first.FileAsync(Filing(owner.Id, input), Ct),
            second.FileAsync(Filing(owner.Id, competingInput) with { Title = "Competing title" }, Ct));

        Assert.Equal(ids[0], ids[1]);
        var read = Assert.IsType<DocumentDetails>(await new DocumentReader(database).GetAsync(ids[0], owner, Ct));
        var asset = Assert.Single(read.Assets);
        var bytes = await ReadBytesAsync(await blobs.OpenOriginalAsync(asset.Sha256, Ct));
        Assert.Equal(read.Title == "Competing title" ? "Synthetic competing original"u8.ToArray() : Original.ToArray(), bytes);
        await using var db = database.CreateDbContext();
        Assert.Equal(1, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task A_new_filing_without_an_original_is_refused()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var writer = new DocumentWriter(database, new ArchiveBlobStore(folder.Path), TimeProvider.System);
        using var input = new MemoryStream(Derivative.ToArray());
        var filing = Filing(owner.Id, input) with { Assets = [new(DocumentAssetKind.Preview, "image/jpeg", input, [])] };
        await Assert.ThrowsAsync<ArgumentException>("filing", () => writer.FileAsync(filing, Ct));
        await using var db = database.CreateDbContext();
        Assert.Equal(0, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Failure_to_store_one_of_several_originals_does_not_publish_a_document()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddOwnerAsync(database);
        var writer = new DocumentWriter(database, new ArchiveBlobStore(folder.Path), TimeProvider.System);
        using var input = new MemoryStream(Original.ToArray());
        var missing = new MemoryStream();
        await missing.DisposeAsync();
        var filing = Filing(owner.Id, input);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => writer.FileAsync(filing with
        {
            Assets = [filing.Assets[0], new(DocumentAssetKind.Original, "application/pdf", missing, [])],
        }, Ct));
        Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "originals")));
        await using var db = database.CreateDbContext();
        Assert.Equal(0, await db.Documents.CountAsync(Ct));
    }

    [Fact]
    public async Task Interruption_after_blob_publication_and_database_save_is_invisible_and_retryable()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var blobs = new ArchiveBlobStore(folder.Path);
        var owner = await AddOwnerAsync(database);
        var reader = new DocumentReader(database);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Original));
        var interruptedId = Guid.Empty;
        var factory = new InterceptedFactory(database.Connection, new InterruptedSave(async (context, token) =>
        {
            interruptedId = Assert.Single(context.ChangeTracker.Entries<Document>()).Entity.Id;
            Assert.Equal(Original.ToArray(), await ReadBytesAsync(await blobs.OpenOriginalAsync(hash, token)));
            Assert.Null(await reader.GetAsync(interruptedId, owner, token));
            throw new IOException("Synthetic interruption before commit.");
        }));
        using var input = new MemoryStream(Original.ToArray());
        var writer = new DocumentWriter(factory, blobs, TimeProvider.System);
        await Assert.ThrowsAsync<IOException>(() => writer.FileAsync(Filing(owner.Id, input), Ct));
        Assert.NotEqual(Guid.Empty, interruptedId);
        Assert.Null(await reader.GetAsync(interruptedId, owner, Ct));
        await using var verify = database.CreateDbContext();
        Assert.Equal(0, await verify.Documents.CountAsync(Ct));
        Assert.Equal(0, await verify.Set<DocumentAsset>().CountAsync(Ct));

        var restartedStore = new ArchiveBlobStore(folder.Path);
        var restartedWriter = new DocumentWriter(database, restartedStore, TimeProvider.System);
        using var retry = new MemoryStream(Original.ToArray());
        var id = await restartedWriter.FileAsync(Filing(owner.Id, retry), Ct);
        var read = Assert.IsType<DocumentDetails>(await reader.GetAsync(id, owner, Ct));
        Assert.Equal(hash, Assert.Single(read.Assets).Sha256);
        Assert.Equal(Original.ToArray(), await ReadBytesAsync(await restartedStore.OpenOriginalAsync(hash, Ct)));
        Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "originals")));
        Assert.Equal(1, await verify.Documents.CountAsync(Ct));
    }

    static DocumentFiling Filing(int owner, Stream original) =>
        new(new("synthetic-scan", "item-1", 1), owner, "Synthetic filing",
            [new(1, 3, []), new(2, 4, [new(PageTextEngine.Tesseract, "Synthetic text")])],
            [new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1), new(2, 2)])]);

    static async Task<SignedInUser> AddOwnerAsync(TestDatabase database)
    {
        await using var db = database.CreateDbContext();
        var owner = new Account { Username = "writer-test", NormalizedUsername = "WRITER-TEST", SecurityStamp = "synthetic" };
        db.Accounts.Add(owner);
        await db.SaveChangesAsync(Ct);
        return new SignedInUser(owner.Id, owner.Username, owner.DisplayName, owner.IsAdmin, owner.SecurityStamp);
    }

    static async Task<byte[]> ReadBytesAsync(Stream stream)
    {
        await using (stream)
        {
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, Ct);
            return bytes.ToArray();
        }
    }

    sealed class InterceptedFactory(DatabaseConnection connection, SaveChangesInterceptor interceptor) : IDbContextFactory<KennyDb>
    {
        public KennyDb CreateDbContext()
        {
            var builder = new DbContextOptionsBuilder<KennyDb>();
            KennyDb.Configure(builder, connection.ConnectionString);
            builder.AddInterceptors(interceptor);
            return new KennyDb(builder.Options);
        }
    }

    sealed class ConcurrentSaves : SaveChangesInterceptor
    {
        readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _arrivals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrivals) == 2)
                _ready.SetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }
    }

    sealed class InterruptedSave(Func<DbContext, CancellationToken, Task> interrupt) : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            await interrupt(Assert.IsType<KennyDb>(eventData.Context), cancellationToken);
            return result;
        }
    }
}
