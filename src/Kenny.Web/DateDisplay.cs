using System.Globalization;
using Kenny.Core.Configuration;
using Kenny.Core.Rules;
using Microsoft.Extensions.Options;

namespace Kenny.Web;

/// <summary>Shows dates and times in the formats of <see cref="DisplayOptions"/>, in the server's local time zone.</summary>
public sealed class DateDisplay(IOptionsMonitor<KennyOptions> options, TimeProvider time)
{
    // Read on each call: the formats can change on the settings page.
    DisplayOptions Display => options.CurrentValue.Display;

    /// <summary>The date alone, such as 26.12.2026.</summary>
    public string Date(DateTimeOffset moment) =>
        Local(moment).ToString(Display.DateFormat, CultureInfo.CurrentCulture);

    /// <summary>Date and time, such as 26.12.2026 14:05.</summary>
    public string DateTime(DateTimeOffset moment) =>
        Date(moment) + " " + Local(moment).ToString(Display.TimeFormat, CultureInfo.CurrentCulture);

    /// <summary>The date format, such as dd.MM.yyyy.</summary>
    public string DatePattern => Display.DateFormat;

    /// <summary>A stored ISO date in the display format; anything else is returned unchanged.</summary>
    public string FromIso(string value) =>
        value.Length > 0 && Dates.ParseIso(value) is { } date ? date.ToString(Display.DateFormat, CultureInfo.CurrentCulture) : value;

    /// <summary>A date typed in the display format (or ISO) as ISO; anything else is returned unchanged.</summary>
    public string ToIso(string typed)
    {
        var text = typed.Trim();
        if (DateOnly.TryParseExact(text, Display.DateFormat, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date))
            return Dates.ToIso(date);
        return Dates.ParseIso(text) is { } iso ? Dates.ToIso(iso) : typed;
    }

    DateTimeOffset Local(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, time.LocalTimeZone);
}
