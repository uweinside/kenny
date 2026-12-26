using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>
/// The shared ledger and budget for every paid AI capability. A PostgreSQL transaction lock makes the estimate check and
/// reservation atomic across concurrent requests. Reservations count conservatively until settled.
/// </summary>
public sealed class Spending(IDbContextFactory<KennyDb> databases, IOptionsMonitor<KennyOptions> options, TimeProvider time)
{
    const decimal Micro = 1_000_000m;
    const long BudgetLock = 4_363_174_634_572_617_728;

    /// <summary>Whether a request with this estimated cost would still fit under today's limit.</summary>
    public async Task<bool> FitsAsync(decimal estimateUsd, CancellationToken cancellationToken)
    {
        var summary = await SummaryAsync(cancellationToken).ConfigureAwait(false);
        return summary.TodayUsd + estimateUsd <= summary.DailyLimitUsd;
    }

    /// <summary>
    /// Atomically reserves an estimate for an in-flight request, or returns null when the shared daily budget is full.
    /// The provider settles the row with actual usage; a process crash leaves the conservative reservation counted.
    /// </summary>
    public async Task<SpendingReservation?> ReserveAsync(
        AiTaskSource source,
        long? taskRunId,
        string provider,
        string model,
        CostKind kind,
        int estimatedUnits,
        decimal estimateUsd,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfNegative(estimateUsd);
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedUnits);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BudgetLock})", cancellationToken).ConfigureAwait(false);
        var midnight = Midnight();
        var today = await TodayAsync(db, midnight, DateOnly.FromDateTime(time.GetLocalNow().Date), cancellationToken).ConfigureAwait(false);
        if (today / Micro + estimateUsd > options.CurrentValue.Mistral.DailyLimitUsd)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var cost = new Cost
        {
            JobId = source.JobId,
            DocumentId = source.DocumentId,
            Source = source.Source,
            SourceItemId = source.SourceItemId,
            SourcePart = source.SourcePart,
            TaskRunId = taskRunId,
            Provider = provider,
            Model = model,
            Kind = kind,
            Time = time.GetUtcNow(),
            Units = estimatedUnits,
            MicroUsd = MicroUsd(estimateUsd),
            Reserved = true,
        };
        db.Costs.Add(cost);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new SpendingReservation(cost.Id, estimateUsd);
    }

    /// <summary>Replaces a reservation with the observed usage and estimated price.</summary>
    public async Task SettleAsync(SpendingReservation reservation, int units, decimal usd, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        ArgumentOutOfRangeException.ThrowIfNegative(usd);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var cost = await db.Costs.SingleAsync(c => c.Id == reservation.CostId, cancellationToken).ConfigureAwait(false);
        if (units == 0 && usd == 0)
            db.Costs.Remove(cost);
        else
        {
            cost.Units = units;
            cost.MicroUsd = MicroUsd(usd);
            cost.Reserved = false;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records an already-completed request for callers that do not need a reservation.</summary>
    public Task RecordAsync(string jobId, CostKind kind, int units, decimal usd, CancellationToken cancellationToken) =>
        RecordAsync(AiTaskSource.ForJob(jobId), null, "Mistral", options.CurrentValue.Mistral.Model, kind, units, usd, cancellationToken);

    /// <summary>Records an already-completed request with full provider and source provenance.</summary>
    public async Task RecordAsync(
        AiTaskSource source,
        long? taskRunId,
        string provider,
        string model,
        CostKind kind,
        int units,
        decimal usd,
        CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.Costs.Add(new Cost
        {
            JobId = source.JobId,
            DocumentId = source.DocumentId,
            TaskRunId = taskRunId,
            Provider = provider,
            Model = model,
            Kind = kind,
            Time = time.GetUtcNow(),
            Units = units,
            MicroUsd = MicroUsd(usd),
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<SpendingSummary> SummaryAsync(CancellationToken cancellationToken)
    {
        var midnight = Midnight();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var today = await TodayAsync(db, midnight, DateOnly.FromDateTime(time.GetLocalNow().Date), cancellationToken).ConfigureAwait(false);
        return new SpendingSummary(today / Micro, options.CurrentValue.Mistral.DailyLimitUsd);
    }

    static async Task<long> TodayAsync(
        KennyDb db,
        DateTimeOffset midnight,
        DateOnly localDate,
        CancellationToken cancellationToken)
    {
        var costs = await db.Costs.AsNoTracking().Where(c => c.Time >= midnight)
            .SumAsync(c => c.MicroUsd, cancellationToken).ConfigureAwait(false);
        var floor = await db.Accounts.AsNoTracking().Where(a => a.DailySpendFloorDate == localDate)
            .Select(a => a.DailySpendFloorMicroUsd).DefaultIfEmpty().MaxAsync(cancellationToken).ConfigureAwait(false);
        return checked(costs + floor);
    }

    DateTimeOffset Midnight()
    {
        var now = time.GetLocalNow();
        // Npgsql accepts only offset zero for timestamptz.
        return new DateTimeOffset(now.Date, now.Offset).ToUniversalTime();
    }

    static long MicroUsd(decimal usd) => (long)Math.Ceiling(usd * Micro);
}
