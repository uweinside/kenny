using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Documents;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Data;

public sealed class DocumentEditorTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static ReadOnlySpan<byte> Original => "Synthetic immutable original"u8;

    [Fact]
    public async Task Confirmed_correction_records_history_and_leaves_archive_bytes_unchanged()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddAccountAsync(database, "owner", "Synthetic Owner");
        var stranger = await AddAccountAsync(database, "stranger", "Synthetic Stranger");
        var field = new DocumentField { Name = "Synthetic reference", Kind = DocumentFieldKind.Text };
        await using (var db = database.CreateDbContext())
        {
            db.Add(field);
            await db.SaveChangesAsync(Ct);
        }

        var time = new FixedTime(new DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero));
        var blobs = new ArchiveBlobStore(folder.Path);
        var writer = new DocumentWriter(database, blobs, time);
        using var original = new MemoryStream(Original.ToArray());
        var id = await writer.FileAsync(new DocumentFiling(
            new("synthetic-scan", "item-1", 1), owner.Id, "Original title",
            [new(1, 7, [new(PageTextEngine.Tesseract, "Synthetic page text")])],
            [new(DocumentAssetKind.Original, "image/jpeg", original, [new(1, 1)])])
        {
            Summary = "Original summary",
            Fields = [new(field.Id, Text: "Before")],
            JobIds = [],
        }, Ct);

        var reader = new DocumentReader(database);
        var editor = new DocumentEditor(database, reader, time);
        Assert.Null(await editor.GetAsync(id, Session(stranger), Ct));
        Assert.Equal(DocumentCorrectionStatus.NotFound,
            (await editor.CorrectAsync(id, new DocumentCorrectionDraft { Revision = 1 }, Session(stranger), Ct)).Status);

        var snapshot = Assert.IsType<DocumentEditorSnapshot>(await editor.GetAsync(id, Session(owner), Ct));
        var hash = Assert.Single(snapshot.Document.Assets).Sha256;
        var draft = DocumentEditor.Draft(snapshot.Document);
        Assert.Equal(1, draft.Revision);
        draft.Metadata.Title = "Corrected title";
        draft.Metadata.Summary = "Corrected summary";
        draft.Metadata.Date = "2026-12-19";
        draft.Metadata.Correspondent = "Synthetic correspondent";
        draft.Metadata.DocumentType = "Synthetic type";
        draft.Metadata.Tags.Add("Synthetic tag");
        draft.Metadata.Fields.Single().Value = "After";

        var result = await editor.CorrectAsync(id, draft, Session(owner), Ct);

        Assert.Equal(DocumentCorrectionStatus.Saved, result.Status);
        var corrected = Assert.IsType<DocumentDetails>(await reader.GetAsync(id, Session(owner), Ct));
        Assert.Equal("Corrected title", corrected.Title);
        Assert.Equal(2, corrected.Revision);
        var history = Assert.Single(corrected.Corrections);
        Assert.Equal("Synthetic Owner", history.ReviewedBy);
        Assert.Equal(time.GetUtcNow(), history.ReviewedAt);
        Assert.Equal("Original title", history.Before.Title);
        Assert.Equal("Corrected title", history.After.Title);
        Assert.Equal("Before", Assert.Single(history.Before.Fields).Value);
        Assert.Equal("After", Assert.Single(history.After.Fields).Value);
        Assert.Equal(hash, Assert.Single(corrected.Assets).Sha256);
        Assert.Equal(Original.ToArray(), await ReadBytesAsync(await blobs.OpenOriginalAsync(hash, Ct)));
        Assert.Empty(corrected.JobIds);
    }

    [Fact]
    public async Task A_stale_or_unchanged_confirmation_does_not_add_correction_history()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        using var folder = new TempFolder();
        var owner = await AddAccountAsync(database, "owner", "Synthetic Owner");
        var writer = new DocumentWriter(database, new ArchiveBlobStore(folder.Path), TimeProvider.System);
        using var original = new MemoryStream(Original.ToArray());
        var id = await writer.FileAsync(new DocumentFiling(
            new("synthetic-import", "item-1", 1), owner.Id, "Synthetic title",
            [new(1, 1, [])],
            [new(DocumentAssetKind.Original, "application/pdf", original, [new(1, 1)])]), Ct);
        var editor = new DocumentEditor(database, new DocumentReader(database), TimeProvider.System);
        var read = Assert.IsType<DocumentDetails>(await new DocumentReader(database).GetAsync(id, Session(owner), Ct));
        var first = DocumentEditor.Draft(read);
        var stale = DocumentEditor.Draft(read);
        first.Metadata.Title = "First correction";
        stale.Metadata.Title = "Stale correction";

        Assert.Equal(DocumentCorrectionStatus.Saved, (await editor.CorrectAsync(id, first, Session(owner), Ct)).Status);
        Assert.Equal(DocumentCorrectionStatus.Conflict, (await editor.CorrectAsync(id, stale, Session(owner), Ct)).Status);
        var current = Assert.IsType<DocumentDetails>(await new DocumentReader(database).GetAsync(id, Session(owner), Ct));
        var unchanged = DocumentEditor.Draft(current);
        Assert.Equal(DocumentCorrectionStatus.Unchanged, (await editor.CorrectAsync(id, unchanged, Session(owner), Ct)).Status);
        var final = Assert.IsType<DocumentDetails>(await new DocumentReader(database).GetAsync(id, Session(owner), Ct));
        Assert.Equal("First correction", final.Title);
        Assert.Single(final.Corrections);
    }

    static async Task<Account> AddAccountAsync(TestDatabase database, string username, string display)
    {
        await using var db = database.CreateDbContext();
        var account = new Account
        {
            Username = username,
            NormalizedUsername = username.ToUpperInvariant(),
            DisplayName = display,
            SecurityStamp = "stamp-" + username,
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account;
    }

    static SignedInUser Session(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp);

    static async Task<byte[]> ReadBytesAsync(Stream stream)
    {
        await using (stream)
        {
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, Ct);
            return bytes.ToArray();
        }
    }
}
