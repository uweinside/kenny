namespace Kenny.Core.Rules;

/// <summary>Values in the form Paperless stores them (OmNom <c>amount</c>, <c>field_value</c>).</summary>
public static class PaperlessValues
{
    public const int MaxTextLength = 128;

    static readonly Dictionary<string, string> Currencies = new(StringComparer.Ordinal)
    {
        ["€"] = "EUR",
        ["eur"] = "EUR",
        ["euro"] = "EUR",
        ["chf"] = "CHF",
        ["$"] = "USD",
        ["usd"] = "USD",
        ["£"] = "GBP",
        ["gbp"] = "GBP",
        ["dm"] = "DEM",
        ["dem"] = "DEM",
    };

    /// <summary>An amount as Paperless expects it, such as <c>EUR1234.50</c>, or null when it is not unambiguous.</summary>
    public static string? Amount(string value)
    {
        var m = Text.FullMatch(Text.Norm(value), @"(-?)\s*([a-z€$£]*)\s*(-?)\s*([0-9](?:[0-9.,' ]*[0-9])?)(?:,-{1,2})?\s*([a-z€$£]*)");
        if (!m.Success)
            return null;
        string sign1 = m.Groups[1].Value, before = m.Groups[2].Value, sign2 = m.Groups[3].Value, number = m.Groups[4].Value, after = m.Groups[5].Value;
        if ((before.Length > 0) == (after.Length > 0) || (sign1.Length > 0 && sign2.Length > 0))
            return null;
        if (!Currencies.TryGetValue(before.Length > 0 ? before : after, out var code))
            return null;

        // Thousands separators: dot, space or apostrophe with a decimal comma; comma, space or apostrophe with a decimal point.
        static string Whole(string separators) => "([0-9]+|[0-9]{1,3}(?:[" + separators + "][0-9]{3})+)";
        var x = Text.FullMatch(number, Whole(". '") + "(?:,([0-9]{2}))?");
        if (!x.Success)
            x = Text.FullMatch(number, Whole(", '") + @"\.([0-9]{2})");
        if (!x.Success)
            return null;

        var digits = new string(x.Groups[1].Value.Where(char.IsAsciiDigit).ToArray());
        var cents = x.Groups[2].Success && x.Groups[2].Length > 0 ? x.Groups[2].Value : "00";
        return code + (sign1.Length > 0 ? sign1 : sign2) + Text.WithoutLeadingZeros(digits) + "." + cents;
    }

    /// <summary>The value in the form of a Paperless custom field type, or the reason it cannot be written.</summary>
    /// <param name="kind">Paperless data type: <c>monetary</c>, <c>date</c>, <c>string</c> or <c>longtext</c>.</param>
    /// <param name="value">The value as the model proposed it.</param>
    public static FieldValue ForField(string kind, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        switch (kind)
        {
            case "monetary":
                var amount = Amount(value);
                return amount is null ? FieldValue.Fail(FieldValueProblem.AmountOrCurrencyUnclear) : FieldValue.Ok(amount);
            case "date":
                var date = Dates.ParseIso(value);
                return date is null ? FieldValue.Fail(FieldValueProblem.DateFormat) : FieldValue.Ok(Dates.ToIso(date.Value));
            case "string":
                return Text.Length(value) <= MaxTextLength ? FieldValue.Ok(value) : FieldValue.Fail(FieldValueProblem.TooLong);
            case "longtext":
                return FieldValue.Ok(value);
            default:
                return FieldValue.Fail(FieldValueProblem.UnsupportedType);
        }
    }
}

/// <summary>A value ready for Paperless, or the reason it is not written.</summary>
public sealed record FieldValue(string Value, FieldValueProblem? Problem)
{
    public static FieldValue Ok(string value) => new(value, null);
    public static FieldValue Fail(FieldValueProblem problem) => new("", problem);
}

public enum FieldValueProblem
{
    AmountOrCurrencyUnclear,
    DateFormat,
    TooLong,
    UnsupportedType,
}
