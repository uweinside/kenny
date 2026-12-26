using System.Data.Common;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Kenny.Tests.Data;

public sealed class DocumentTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Archive_retains_pages_text_assets_and_metadata_after_source_job_is_removed()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var sourceJob = NewJob();
        var laterJob = NewJob();
        var owner = NewAccount("archive-owner");
        var first = new DocumentPage { Number = 1, SourceNumber = 3 };
        var blank = new DocumentPage { Number = 2, SourceNumber = 4 };
        var last = new DocumentPage { Number = 3, SourceNumber = 5 };
        first.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Tesseract, Text = "Synthetic local text" });
        first.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Mistral, Text = "Synthetic cloud text" });
        last.Texts.Add(new DocumentPageText { Engine = PageTextEngine.Tesseract, Text = "" });

        Guid documentId;
        var date = new DateOnly(2026, 12, 20);
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.Add(owner);
            db.Jobs.AddRange(sourceJob, laterJob);
            await db.SaveChangesAsync(Ct);

            var document = new Document
            {
                OwnerId = owner.Id,
                Source = "scan",
                SourceItemId = sourceJob.Id,
                SourcePart = 2,
                Title = "Synthetic specimen",
                Summary = "An archive test fixture",
                DocumentDate = date,
                Correspondent = new Correspondent { Name = "Example correspondent" },
                Type = new DocumentType { Name = "Example type" },
                Tags = { new DocumentTag { Name = "Sample" }, new DocumentTag { Name = "Example" } },
                Pages = { last, first, blank },
                Assets =
                {
                    Asset(DocumentAssetKind.Original, 'a', 3, first, blank, last),
                    Asset(DocumentAssetKind.Preview, 'b', 1, blank),
                    Asset(DocumentAssetKind.ArchivePdf, 'c', 1, first, last),
                },
                Fields =
                {
                    new DocumentFieldValue { Field = Field("Amount", DocumentFieldKind.Money), Kind = DocumentFieldKind.Money, Number = 12.35m, Currency = "EUR" },
                    new DocumentFieldValue { Field = Field("Date", DocumentFieldKind.Date), Kind = DocumentFieldKind.Date, Date = date },
                    new DocumentFieldValue { Field = Field("Flag", DocumentFieldKind.Boolean), Kind = DocumentFieldKind.Boolean, Boolean = false },
                    new DocumentFieldValue { Field = Field("Count", DocumentFieldKind.WholeNumber), Kind = DocumentFieldKind.WholeNumber, WholeNumber = 0 },
                    new DocumentFieldValue { Field = Field("Ratio", DocumentFieldKind.Number), Kind = DocumentFieldKind.Number, Number = 1.25m },
                    new DocumentFieldValue { Field = Field("Reference", DocumentFieldKind.Text), Kind = DocumentFieldKind.Text, Text = "0012" },
                },
                Jobs = { new DocumentJob { JobId = sourceJob.Id }, new DocumentJob { JobId = laterJob.Id } },
            };
            documentId = document.Id;
            db.Documents.AddRange(document, new Document
            {
                OwnerId = owner.Id,
                Source = "scan",
                SourceItemId = sourceJob.Id,
                Title = "Another synthetic part",
                Assets = { Asset(DocumentAssetKind.Original, 'a', 1) },
                Jobs = { new DocumentJob { JobId = sourceJob.Id } },
            });
            await db.SaveChangesAsync(Ct);
        }

        var reader = new DocumentReader(database);
        var before = Assert.IsType<DocumentDetails>(await reader.GetAsync(documentId, Session(owner), Ct));
        Assert.Equal(2, before.JobIds.Count);
        await using (var db = database.CreateDbContext())
        {
            Assert.Equal(2, await db.Documents.CountAsync(d => d.Jobs.Any(j => j.JobId == sourceJob.Id), Ct));
            await db.Jobs.Where(j => j.Id == sourceJob.Id).ExecuteDeleteAsync(Ct);
        }

        var read = Assert.IsType<DocumentDetails>(await reader.GetAsync(documentId, Session(owner), Ct));
        Assert.Equal(documentId, read.Id);
        Assert.Equal([laterJob.Id], read.JobIds);
        Assert.Equal(new DocumentDetails.SourceLink("scan", sourceJob.Id, 2), read.Source);
        Assert.Equal(owner.Id, read.OwnerId);
        Assert.Equal("Synthetic specimen", read.Title);
        Assert.Equal("An archive test fixture", read.Summary);
        Assert.Equal(date, read.DocumentDate);
        Assert.Equal("Example correspondent", read.Correspondent?.Name);
        Assert.Equal("Example type", read.Type?.Name);
        Assert.Equal(["Example", "Sample"], read.Tags.Select(t => t.Name));
        Assert.Equal([12.35m, 1.25m], read.Fields.Where(f => f.Number.HasValue).Select(f => f.Number));
        Assert.Equal("EUR", read.Fields.Single(f => f.Kind == DocumentFieldKind.Money).Currency);
        Assert.Equal(date, read.Fields.Single(f => f.Kind == DocumentFieldKind.Date).Date);
        Assert.False(read.Fields.Single(f => f.Kind == DocumentFieldKind.Boolean).Boolean);
        Assert.Equal(0L, read.Fields.Single(f => f.Kind == DocumentFieldKind.WholeNumber).WholeNumber);
        Assert.Equal("0012", read.Fields.Single(f => f.Kind == DocumentFieldKind.Text).Text);
        Assert.Equal([first.Id, blank.Id, last.Id], read.Pages.Select(p => p.Id));
        Assert.Equal([3, 4, 5], read.Pages.Select(p => p.SourceNumber));
        Assert.Equal("Synthetic local text", read.Pages[0].Texts.Single(t => t.Engine == PageTextEngine.Tesseract).Text);
        Assert.Equal("Synthetic cloud text", read.Pages[0].Texts.Single(t => t.Engine == PageTextEngine.Mistral).Text);
        Assert.Empty(read.Pages[1].Texts);
        Assert.Equal("", Assert.Single(read.Pages[2].Texts).Text);
        var original = read.Assets.Single(a => a.Kind == DocumentAssetKind.Original);
        Assert.Equal(new string('a', 64), original.Sha256);
        Assert.Equal(new DocumentDetails.AssetPage(blank.Id, 4), original.Pages[1]);
        var preview = read.Assets.Single(a => a.Kind == DocumentAssetKind.Preview);
        Assert.Equal(new DocumentDetails.AssetPage(blank.Id, 1), Assert.Single(preview.Pages));
        var derivative = read.Assets.Single(a => a.Kind == DocumentAssetKind.ArchivePdf);
        Assert.Equal("application/pdf", derivative.MediaType);
        Assert.Equal([new(first.Id, 1), new(last.Id, 2)], derivative.Pages);
    }

    [Fact]
    public async Task Asset_page_mapping_cannot_point_to_another_document()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = NewAccount("owner");
        db.Accounts.Add(owner);
        await db.SaveChangesAsync(Ct);
        var page = new DocumentPage { Number = 1, SourceNumber = 1 };
        var otherPage = new DocumentPage { Number = 1, SourceNumber = 1 };
        db.Documents.AddRange(
            new Document
            {
                OwnerId = owner.Id,
                Source = "synthetic",
                SourceItemId = "1",
                Title = "First specimen",
                Pages = { page },
                Assets = { Asset(DocumentAssetKind.Original, 'a', 1, page) },
            },
            new Document
            {
                OwnerId = owner.Id,
                Source = "synthetic",
                SourceItemId = "2",
                Title = "Second specimen",
                Pages = { otherPage },
            });
        await db.SaveChangesAsync(Ct);

        var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Set<DocumentAssetPage>()
            .ExecuteUpdateAsync(p => p.SetProperty(m => m.PageId, otherPage.Id), Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
    }

    [Fact]
    public async Task Only_current_owner_or_household_sessions_can_read_documents()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = NewAccount("owner");
        var other = NewAccount("other");
        var admin = NewAccount("admin");
        admin.IsAdmin = true;
        Guid id;
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.AddRange(owner, other, admin);
            await db.SaveChangesAsync(Ct);
            var document = new Document { OwnerId = owner.Id, Source = "synthetic", SourceItemId = "1", Title = "Private specimen" };
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
            id = document.Id;
        }

        var reader = new DocumentReader(database);
        Assert.NotNull(await reader.GetAsync(id, Session(owner), Ct));
        Assert.Null(await reader.GetAsync(id, Session(other), Ct));
        Assert.Null(await reader.GetAsync(id, Session(admin), Ct));
        Assert.Null(await reader.GetAsync(Guid.NewGuid(), Session(owner), Ct));

        await using (var db = database.CreateDbContext())
            await db.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(d => d.SetProperty(p => p.HouseholdVisible, true), Ct);

        Assert.NotNull(await reader.GetAsync(id, Session(other), Ct));
        Assert.Null(await reader.GetAsync(id, null, Ct));
        Assert.Null(await reader.GetAsync(id, Session(owner) with { SecurityStamp = "stale" }, Ct));
        Assert.Null(await reader.GetAsync(id, Session(owner) with { Id = int.MaxValue }, Ct));

        await using (var db = database.CreateDbContext())
            await db.Accounts.Where(a => a.Id == other.Id).ExecuteUpdateAsync(a => a.SetProperty(p => p.Disabled, true), Ct);

        Assert.Null(await reader.GetAsync(id, Session(other), Ct));
    }

    [Fact]
    public async Task Asset_lookup_checks_access_in_one_query_without_loading_the_document()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var owner = NewAccount("asset-owner");
        var other = NewAccount("asset-other");
        var asset = Asset(DocumentAssetKind.Preview, 'b', 1);
        Guid documentId;
        Guid otherDocumentId;
        await using (var db = database.CreateDbContext())
        {
            db.Accounts.AddRange(owner, other);
            await db.SaveChangesAsync(Ct);
            var document = new Document
            {
                OwnerId = owner.Id,
                Source = "synthetic",
                SourceItemId = "asset",
                Title = "Synthetic",
                Assets = { asset },
            };
            db.Documents.Add(document);
            var otherDocument = new Document
            {
                OwnerId = owner.Id,
                Source = "synthetic",
                SourceItemId = "other-asset",
                Title = "Synthetic",
                Assets = { Asset(DocumentAssetKind.Preview, 'b', 1) },
            };
            db.Documents.Add(otherDocument);
            await db.SaveChangesAsync(Ct);
            documentId = document.Id;
            otherDocumentId = otherDocument.Id;
        }
        var commands = new CountingCommands();
        var reader = new DocumentReader(new CountingFactory(database.Connection, commands));
        var found = Assert.IsType<DocumentAssetReference>(await reader.GetAssetAsync(documentId, asset.Id, Session(owner), Ct));
        Assert.Equal(asset.Sha256, found.Sha256);
        Assert.Equal(1, commands.Count);
        Assert.Null(await reader.GetAssetAsync(documentId, asset.Id, Session(other), Ct));
        Assert.Null(await reader.GetAssetAsync(documentId, asset.Id, Session(owner) with { SecurityStamp = "stale" }, Ct));
        Assert.Null(await reader.GetAssetAsync(Guid.NewGuid(), asset.Id, Session(owner), Ct));
        Assert.Null(await reader.GetAssetAsync(otherDocumentId, asset.Id, Session(owner), Ct));
        Assert.Null(await reader.GetAssetAsync(documentId, Guid.NewGuid(), Session(owner), Ct));
        var before = commands.Count;
        Assert.NotNull(await reader.GetAsync(documentId, Session(owner), Ct));
        Assert.True(commands.Count - before > 1);
        await using (var db = database.CreateDbContext())
            await db.Accounts.Where(a => a.Id == owner.Id).ExecuteUpdateAsync(a => a.SetProperty(p => p.Disabled, true), Ct);
        Assert.Null(await reader.GetAssetAsync(documentId, asset.Id, Session(owner), Ct));
    }

    [Theory]
    [InlineData(true, PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData(false, PostgresErrorCodes.CheckViolation)]
    public async Task Field_value_must_match_its_definition_and_contain_a_valid_typed_value(bool changeDefinition, string error)
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        await using var db = database.CreateDbContext();
        var owner = NewAccount("owner");
        db.Accounts.Add(owner);
        await db.SaveChangesAsync(Ct);
        var dateField = Field("Date", DocumentFieldKind.Date);
        db.Add(dateField);
        db.Documents.Add(new Document
        {
            OwnerId = owner.Id,
            Source = "synthetic",
            SourceItemId = "1",
            Title = "Synthetic specimen",
            Fields = { new DocumentFieldValue
            {
                Field = Field("Amount", DocumentFieldKind.Money), Kind = DocumentFieldKind.Money, Number = 12m, Currency = "EUR",
            } },
        });
        await db.SaveChangesAsync(Ct);

        var fields = db.Set<DocumentFieldValue>();
        var failure = await Assert.ThrowsAsync<PostgresException>(() => changeDefinition
            ? fields.ExecuteUpdateAsync(f => f.SetProperty(p => p.FieldId, dateField.Id), Ct)
            : fields.ExecuteUpdateAsync(f => f.SetProperty(p => p.Currency, (string?)null), Ct));
        Assert.Equal(error, failure.SqlState);
    }

    static DocumentAsset Asset(DocumentAssetKind kind, char hash, int start, params DocumentPage[] pages)
    {
        var asset = new DocumentAsset
        {
            Kind = kind,
            Sha256 = new string(hash, 64),
            MediaType = kind == DocumentAssetKind.Preview ? "image/jpeg" : "application/pdf",
        };
        for (var index = 0; index < pages.Length; index++)
            asset.Pages.Add(new DocumentAssetPage { Page = pages[index], Number = start + index });
        return asset;
    }

    static DocumentField Field(string name, DocumentFieldKind kind) => new() { Name = name, Kind = kind };

    static Account NewAccount(string name) =>
        new() { Username = name, NormalizedUsername = name.ToUpperInvariant(), DisplayName = name, SecurityStamp = Guid.NewGuid().ToString("N") };

    static SignedInUser Session(Account account) => new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);

    static Job NewJob() => new()
    {
        Id = JobFolders.NewId(),
        User = "archive-owner",
        Scanner = "Fake",
        Preset = "test",
        Created = TimeProvider.System.GetUtcNow(),
        Updated = TimeProvider.System.GetUtcNow(),
    };

    sealed class CountingCommands : DbCommandInterceptor
    {
        int _count;
        public int Count => _count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    sealed class CountingFactory(DatabaseConnection connection, DbCommandInterceptor interceptor) : IDbContextFactory<KennyDb>
    {
        public KennyDb CreateDbContext()
        {
            var builder = new DbContextOptionsBuilder<KennyDb>();
            KennyDb.Configure(builder, connection.ConnectionString);
            builder.AddInterceptors(interceptor);
            return new KennyDb(builder.Options);
        }
    }
}
