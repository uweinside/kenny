using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Ai;

public sealed class SpendingTests : IDisposable
{
    readonly TestDatabase _database = PostgresFixture.Instance.CreateDatabase();
    readonly FixedTime _time = new(new DateTimeOffset(2026, 12, 19, 22, 30, 0, TimeSpan.Zero), TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
    readonly Spending _spending;

    public SpendingTests()
    {
        var options = new KennyOptions();
        options.Mistral.DailyLimitUsd = 5m;
        _spending = new Spending(_database, new Monitor(options), _time);
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Request_that_fits_under_the_daily_limit_is_allowed()
    {
        await _spending.RecordAsync("job", CostKind.Ocr, 1000, 4m, Ct);

        Assert.True(await _spending.FitsAsync(1m, Ct));
        Assert.False(await _spending.FitsAsync(1.001m, Ct));
    }

    [Fact]
    public async Task Daily_limit_covers_ocr_and_chat_together()
    {
        await _spending.RecordAsync("a", CostKind.Ocr, 3, 0.012m, Ct);
        await _spending.RecordAsync("b", CostKind.Chat, 1000, 0.5m, Ct);

        var summary = await _spending.SummaryAsync(Ct);

        Assert.Equal(0.512m, summary.TodayUsd);
        Assert.Equal(5m, summary.DailyLimitUsd);
    }

    [Fact]
    public async Task Limit_resets_at_local_midnight()
    {
        // 22:30 UTC is 23:30 in Berlin; an hour later it is the next local day.
        await _spending.RecordAsync("job", CostKind.Ocr, 1250, 5m, Ct);
        Assert.False(await _spending.FitsAsync(0.004m, Ct));

        _time.Now = _time.Now.AddHours(1);

        Assert.True(await _spending.FitsAsync(0.004m, Ct));
        Assert.Equal(0m, (await _spending.SummaryAsync(Ct)).TodayUsd);
    }

    [Fact]
    public async Task Spending_in_the_first_hour_after_local_midnight_counts_for_the_new_day()
    {
        // 23:10 UTC is 00:10 in Berlin, already the new local day but still the old day in UTC.
        _time.Now = new DateTimeOffset(2026, 12, 19, 23, 10, 0, TimeSpan.Zero);
        await _spending.RecordAsync("job", CostKind.Ocr, 1250, 5m, Ct);

        _time.Now = _time.Now.AddMinutes(20);

        Assert.Equal(5m, (await _spending.SummaryAsync(Ct)).TodayUsd);
        Assert.False(await _spending.FitsAsync(0.004m, Ct));
    }

    [Fact]
    public async Task Spending_before_local_midnight_does_not_count_for_the_new_day()
    {
        // 22:50 UTC is 23:50 in Berlin, the previous local day.
        _time.Now = new DateTimeOffset(2026, 12, 19, 22, 50, 0, TimeSpan.Zero);
        await _spending.RecordAsync("job", CostKind.Ocr, 1250, 5m, Ct);

        _time.Now = _time.Now.AddMinutes(20);

        Assert.Equal(0m, (await _spending.SummaryAsync(Ct)).TodayUsd);
    }

    [Fact]
    public async Task Spending_floor_preserves_a_reset_day_and_expires_at_local_midnight()
    {
        await using (var db = _database.CreateDbContext())
        {
            db.Accounts.Add(new Account
            {
                Username = "synthetic",
                NormalizedUsername = "SYNTHETIC",
                DisplayName = "Synthetic",
                PasswordHash = "not-used",
                SecurityStamp = "synthetic",
                Created = TimeProvider.System.GetUtcNow(),
                Changed = TimeProvider.System.GetUtcNow(),
                DailySpendFloorDate = DateOnly.FromDateTime(_time.GetLocalNow().Date),
                DailySpendFloorMicroUsd = 4_500_000,
            });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(4.5m, (await _spending.SummaryAsync(Ct)).TodayUsd);
        Assert.False(await _spending.FitsAsync(0.501m, Ct));

        _time.Now = _time.Now.AddHours(1);

        Assert.Equal(0m, (await _spending.SummaryAsync(Ct)).TodayUsd);
        Assert.True(await _spending.FitsAsync(5m, Ct));
    }

    [Fact]
    public async Task Concurrent_reservations_share_the_daily_limit_atomically()
    {
        var reservations = await Task.WhenAll(Enumerable.Range(1, 10).Select(i =>
            _spending.ReserveAsync(
                AiTaskSource.ForJob($"job-{i}"),
                null,
                "Mistral",
                "chat-test",
                i % 2 == 0 ? CostKind.Ocr : CostKind.Chat,
                1000,
                1m,
                Ct)));

        Assert.Equal(5, reservations.Count(r => r is not null));
        Assert.Equal(5m, (await _spending.SummaryAsync(Ct)).TodayUsd);
        Assert.Null(await _spending.ReserveAsync(
            AiTaskSource.ForJob("too-much"),
            null,
            "Mistral",
            "chat-test",
            CostKind.Chat,
            1000,
            0.001m,
            Ct));
    }

    public void Dispose() => _database.Dispose();

    sealed class Monitor(KennyOptions value) : IOptionsMonitor<KennyOptions>
    {
        public KennyOptions CurrentValue => value;
        public KennyOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<KennyOptions, string?> listener) => null;
    }
}
