using Kenny.RecoveryRehearsal;
using Kenny.Tests.Data;

namespace Kenny.Tests.Recovery;

public sealed class RecoveryRehearsalTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rehearsal_verifies_database_jobs_drafts_archive_history_and_search_together()
    {
        using var database = PostgresFixture.Instance.CreateDatabase(empty: true);
        using var folder = new TempFolder();
        var source = Path.Combine(folder.Path, "source");
        var manifest = await RecoveryRehearsal.RecoveryRehearsal.SeedAsync(database, source, Ct);

        var verified = await RecoveryRehearsal.RecoveryRehearsal.VerifyAsync(database, source, Ct);

        Assert.Equal(manifest.DocumentId, verified.DocumentId);
        Assert.Equal(manifest.Files, verified.Files);
        Assert.Equal(manifest.Assets, verified.Assets);
        Assert.Equal(5, manifest.Files.Count);
    }

    [Fact]
    public async Task A_missing_job_file_fails_explicitly()
    {
        using var database = PostgresFixture.Instance.CreateDatabase(empty: true);
        using var folder = new TempFolder();
        var source = Path.Combine(folder.Path, "source");
        var manifest = await RecoveryRehearsal.RecoveryRehearsal.SeedAsync(database, source, Ct);
        var expected = manifest.Files.Single(f => f.Path.EndsWith("review.json", StringComparison.Ordinal));
        File.Delete(Path.Combine(source, expected.Path));

        var error = await Assert.ThrowsAsync<RecoveryVerificationException>(
            () => RecoveryRehearsal.RecoveryRehearsal.VerifyAsync(database, source, Ct));

        Assert.StartsWith("Missing recovery file: jobs/", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mismatched_archive_file_fails_explicitly()
    {
        using var database = PostgresFixture.Instance.CreateDatabase(empty: true);
        using var folder = new TempFolder();
        var source = Path.Combine(folder.Path, "source");
        var manifest = await RecoveryRehearsal.RecoveryRehearsal.SeedAsync(database, source, Ct);
        var expected = manifest.Files.Single(f => f.Path.StartsWith("archive/originals/", StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(source, expected.Path), "damaged", Ct);

        var error = await Assert.ThrowsAsync<RecoveryVerificationException>(
            () => RecoveryRehearsal.RecoveryRehearsal.VerifyAsync(database, source, Ct));

        Assert.Equal($"Recovery file hash mismatch: {expected.Path}.", error.Message);
    }

    [Fact]
    public async Task A_missing_database_job_fails_explicitly()
    {
        using var database = PostgresFixture.Instance.CreateDatabase(empty: true);
        using var folder = new TempFolder();
        var source = Path.Combine(folder.Path, "source");
        var manifest = await RecoveryRehearsal.RecoveryRehearsal.SeedAsync(database, source, Ct);
        await using (var db = database.CreateDbContext())
        {
            var job = await db.Jobs.FindAsync([manifest.ReviewJobId], Ct);
            db.Jobs.Remove(job!);
            await db.SaveChangesAsync(Ct);
        }

        var error = await Assert.ThrowsAsync<RecoveryVerificationException>(
            () => RecoveryRehearsal.RecoveryRehearsal.VerifyAsync(database, source, Ct));

        Assert.Equal("The restored job rows do not match the recovery manifest.", error.Message);
    }
}
