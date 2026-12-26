using System.Globalization;

namespace Kenny.Core.Rules;

/// <summary>Date checks against quotations (OmNom <c>date_matches</c>, <c>period_matches</c>).</summary>
public static class Dates
{
    static readonly string[] MonthNames = ["januar", "februar", "märz", "april", "mai", "juni", "juli", "august", "september", "oktober", "november", "dezember"];
    static readonly string[] MonthPrefixes = ["jan", "feb", "mär", "apr", "mai", "jun", "jul", "aug", "sep", "okt", "nov", "dez"];
    const string Month = @"(jan(?:uar)?|feb(?:ruar)?|märz?|maerz|mrz|apr(?:il)?|mai|jun[i]?|jul[i]?|aug(?:ust)?|sept?(?:ember)?|okt(?:ober)?|nov(?:ember)?|dez(?:ember)?)\b\.?";

    /// <summary>A date as Python's <c>date.fromisoformat</c> reads it: <c>YYYY-MM-DD</c> or <c>YYYYMMDD</c>.</summary>
    public static DateOnly? ParseIso(string value)
    {
        string[] formats = ["yyyy-MM-dd", "yyyyMMdd"];
        return DateOnly.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    public static string ToIso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>True when the quotation contains the date, numeric, ISO or with a German month name.</summary>
    public static bool Matches(DateOnly date, string quote)
    {
        var name = MonthNames[date.Month - 1];
        var names = new SortedSet<string>(StringComparer.Ordinal) { name, name[..3] };
        if (date.Month == 3)
        {
            names.Add("maerz");
            names.Add("mrz");
        }
        if (date.Month == 9)
            names.Add("sept");

        const string sep = @"\s*[./,–-]\s*";
        var day = "0?" + date.Day.ToString(CultureInfo.InvariantCulture);
        var month = "0?" + date.Month.ToString(CultureInfo.InvariantCulture);
        var year = date.Year.ToString(CultureInfo.InvariantCulture);
        var numeric = day + sep + month + sep + "(?:" + year + "|" + year[^2..] + ")";
        var iso = year + sep + month + sep + day;
        var words = day + @"(?:\s*\.\s*|\s+)(?:" + string.Join("|", names) + @")\.?\s+" + year;
        return Text.IsMatch(Text.Norm(quote), @"(?<!\d)(?:" + numeric + "|" + iso + "|" + words + @")(?!\d)");
    }

    /// <summary>
    /// Checks the start (<paramref name="end"/> false) or end of a billing period against a quotation:
    /// <see cref="PeriodMatch.Direct"/> for a range such as <c>01.01. - 31.12.2024</c>,
    /// <see cref="PeriodMatch.Derived"/> for whole months or years.
    /// </summary>
    public static PeriodMatch MatchesPeriod(DateOnly date, string quote, bool end)
    {
        var q = Text.Norm(quote);
        const string day = @"(\d{1,2})\s*\.?\s*(?:[./]\s*(\d{1,2})|" + Month + ")";
        foreach (System.Text.RegularExpressions.Match m in Text.Matches(q, @"(?<![\d.,/])" + day + @"\s*\.?\s*(?:-|–|—|bis(?:\s+zum)?)\s*" + day + @"\s*[./]?\s*(\d{4}|\d{2})(?!\d)"))
        {
            var a = (Month: m.Groups[2].Success ? Text.ParseInt(m.Groups[2].Value) : MonthNumber(m.Groups[3].Value), Day: Text.ParseInt(m.Groups[1].Value));
            var b = (Month: m.Groups[5].Success ? Text.ParseInt(m.Groups[5].Value) : MonthNumber(m.Groups[6].Value), Day: Text.ParseInt(m.Groups[4].Value));
            var y = m.Groups[7].Value;
            var year = Text.ParseInt(y) + (y.Length == 4 ? 0 : Text.ParseInt(y) >= 70 ? 1900 : 2000);
            var later = a.Month > b.Month || (a.Month == b.Month && a.Day > b.Day);
            var expected = end ? (year, b.Month, b.Day) : (year - (later ? 1 : 0), a.Month, a.Day);
            if ((date.Year, date.Month, date.Day) == expected)
                return PeriodMatch.Direct;
        }

        if (Text.IsMatch(q, @"\d{1,2}\s*[./]\s*\d{1,2}\s*[./]|\d{4}-\d{2}-\d{2}|\d{1,2}\.?\s*" + Month))
            return PeriodMatch.None;

        var found = Text.Matches(q, @"(?<![\d./])(0?[1-9]|1[0-2])\s*[./]\s*((?:19|20)\d\d)(?!\d)|\b" + Month + @"(?:\s*((?:19|20)\d\d)\b)?")
            .Select(m => m.Groups[1].Success && m.Groups[1].Length > 0
                ? (Month: Text.ParseInt(m.Groups[1].Value), Year: (int?)Text.ParseInt(m.Groups[2].Value))
                : (Month: MonthNumber(m.Groups[3].Value), Year: m.Groups[4].Success && m.Groups[4].Length > 0 ? Text.ParseInt(m.Groups[4].Value) : (int?)null))
            .ToList();

        int targetMonth, targetYear;
        if (found.Count > 0)
        {
            // "Januar bis März 2024" names the year once, at the end.
            if (found[^1].Year is null)
                return PeriodMatch.None;
            var (m, y) = end ? found[^1] : found[0];
            targetMonth = m;
            targetYear = y ?? found[^1].Year!.Value - (m > found[^1].Month ? 1 : 0);
        }
        else
        {
            var years = Text.Matches(q, @"(?<![\w.,/-])(?:19|20)\d\d(?![\w/-]|[.,]\d)").Select(m => m.Value).Distinct().ToList();
            if (years.Count != 1)
                return PeriodMatch.None;
            targetMonth = end ? 12 : 1;
            targetYear = Text.ParseInt(years[0]);
        }

        var expectedDay = end
            ? new DateOnly(targetYear, targetMonth, DateTime.DaysInMonth(targetYear, targetMonth))
            : new DateOnly(targetYear, targetMonth, 1);
        return date == expectedDay ? PeriodMatch.Derived : PeriodMatch.None;
    }

    static int MonthNumber(string word) =>
        word is "maerz" or "mrz" ? 3 : Array.IndexOf(MonthPrefixes, word[..3]) + 1;
}

public enum PeriodMatch
{
    None,

    /// <summary>A range that names the date directly.</summary>
    Direct,

    /// <summary>The first or last day of a month or year that the quotation names.</summary>
    Derived,
}
