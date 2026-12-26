using System.Globalization;
using Kenny.Core.Configuration;
using Kenny.Web;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Web;

public sealed class DateDisplayTests
{
    static DateDisplay Display(DisplayOptions display, TimeZoneInfo zone) =>
        new(new FixedMonitor(new KennyOptions { Display = display }), new ZoneTime(zone));

    [Fact]
    public void Dates_are_shown_as_day_month_year_by_default()
    {
        var display = Display(new DisplayOptions(), TimeZoneInfo.Utc);

        var moment = new DateTimeOffset(2026, 12, 26, 14, 5, 0, TimeSpan.Zero);

        Assert.Equal("26.12.2026", display.Date(moment));
        Assert.Equal("26.12.2026 14:05", display.DateTime(moment));
    }

    [Fact]
    public void Configured_formats_and_the_local_time_zone_are_used()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Plus one", TimeSpan.FromHours(1), "Plus one", "Plus one");
        var display = Display(new DisplayOptions { DateFormat = "yyyy-MM-dd", TimeFormat = "HH:mm:ss" }, zone);

        // 23:30 UTC is already the next day one hour east.
        var moment = new DateTimeOffset(2026, 12, 25, 23, 30, 0, TimeSpan.Zero);

        Assert.Equal("2026-12-26 00:30:00", display.DateTime(moment));
    }

    [Fact]
    public void Configured_named_dates_follow_the_active_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de");
            var display = Display(new DisplayOptions { DateFormat = "d. MMMM yyyy" }, TimeZoneInfo.Utc);

            Assert.Equal("26. Dezember 2026", display.Date(new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    sealed class FixedMonitor(KennyOptions value) : IOptionsMonitor<KennyOptions>
    {
        public KennyOptions CurrentValue => value;
        public KennyOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<KennyOptions, string?> listener) => null;
    }

    sealed class ZoneTime(TimeZoneInfo zone) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => zone;
    }
}
