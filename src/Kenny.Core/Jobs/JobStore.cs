using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Jobs;

/// <summary>Reads and changes job rows. Every change is saved before it is announced through <see cref="JobEvents"/>.</summary>
public sealed class JobStore(IDbContextFactory<KennyDb> databases, JobEvents events, TimeProvider time)
{
    public Task<Job> AddAsync(Job job, CancellationToken cancellationToken) =>
        AddAsync(job, rememberCapture: false, cancellationToken);

    internal Task<Job> AddCaptureAsync(Job job, CancellationToken cancellationToken) =>
        AddAsync(job, rememberCapture: true, cancellationToken);

    async Task<Job> AddAsync(Job job, bool rememberCapture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using (var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            db.Jobs.Add(job);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (rememberCapture)
            {
                var username = job.User.ToUpperInvariant();
                await db.Accounts.Where(a => a.NormalizedUsername == username)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.LastScanner, job.Scanner)
                        .SetProperty(a => a.LastPreset, job.Preset), cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        events.Raise(job.Id);
        return job.Copy();
    }

    /// <summary>Returns the account's last capture selection, independently of job retention.</summary>
    public async Task<CaptureSelection?> LastCaptureAsync(string user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var username = user.ToUpperInvariant();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Accounts.Where(a => a.NormalizedUsername == username)
            .Select(a => a.LastScanner != null && a.LastPreset != null ? new CaptureSelection(a.LastScanner, a.LastPreset) : null)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Job> AddPdfAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.OriginalSha256 is not { Length: 64 } sha256)
            throw new ArgumentException("A PDF intake job needs an original SHA-256.", nameof(job));
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({sha256}, 0))", cancellationToken).ConfigureAwait(false);
        job.ExactDuplicate = await db.Jobs.AnyAsync(j => j.OriginalSha256 == sha256, cancellationToken).ConfigureAwait(false);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        events.Raise(job.Id);
        return job.Copy();
    }

    public async Task<Job?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Jobs that are neither done nor cancelled, newest first.</summary>
    public async Task<IReadOnlyList<Job>> ListOpenAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Jobs.AsNoTracking()
            .Where(j => j.State != JobState.Done && j.State != JobState.Cancelled)
            .OrderByDescending(j => j.Created)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes a job and saves it. Returns the saved job, or null when it does not exist. The row stays locked from read to
    /// save, so concurrent changes to the same job (the scan loop, a cancel, processing) apply one after the other and none
    /// is lost; changes to different jobs do not wait for each other.
    /// </summary>
    public Task<Job?> UpdateAsync(string jobId, Action<Job> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        return UpdateIfAsync(jobId, job =>
        {
            change(job);
            return true;
        }, cancellationToken);
    }

    /// <summary>Checks and changes a locked job. A rejected change leaves its timestamp and notifications alone.</summary>
    internal Task<Job?> UpdateIfAsync(string jobId, Func<Job, bool> change, CancellationToken cancellationToken) =>
        UpdateIfAsync(jobId, change, afterCommit: null, cancellationToken);

    internal async Task<Job?> UpdateIfAsync(string jobId, Func<Job, bool> change, Action? afterCommit, CancellationToken cancellationToken)
    {
        Job job;
        await using (var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var found = await db.Jobs.FromSql($"SELECT * FROM jobs WHERE id = {jobId} FOR UPDATE")
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (found is null || !change(found))
                return null;
            found.Updated = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            job = found.Copy();
        }
        afterCommit?.Invoke();
        events.Raise(jobId);
        return job;
    }

    /// <summary>Jobs matching <paramref name="filter"/>, for start-up recovery and retention.</summary>
    public async Task<IReadOnlyList<Job>> FindAsync(System.Linq.Expressions.Expression<Func<Job, bool>> filter, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Jobs.AsNoTracking().Where(filter).ToListAsync(cancellationToken).ConfigureAwait(false);
    }
}
