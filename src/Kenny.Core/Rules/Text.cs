using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Kenny.Core.Rules;

/// <summary>
/// Text normalisation as in OmNom (<c>clean</c>, <c>norm</c>, <c>flat</c>), with Python's semantics:
/// <c>str.split()</c> whitespace, <c>str.casefold()</c> and <c>str.isalnum()</c>.
/// </summary>
public static class Text
{
    /// <summary>Upper bound for every regular expression run on OCR text, which is untrusted input.</summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    const RegexOptions Options = RegexOptions.CultureInvariant;

    /// <summary>Collapses whitespace runs to one space and trims (Python <c>' '.join(s.split())</c>).</summary>
    public static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var sb = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var c in value)
        {
            if (IsPythonSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary><see cref="Clean"/> and case folding (OmNom <c>norm</c>).</summary>
    public static string Norm(string? value) => Casefold(Clean(value));

    /// <summary>Letters and digits of the NFKD form of <see cref="Norm"/>, so accents and punctuation vanish (OmNom <c>flat</c>).</summary>
    public static string Flat(string? value)
    {
        var sb = new StringBuilder();
        foreach (var rune in Norm(value).Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || Rune.IsNumber(rune))
                sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    /// <summary>Python <c>str.casefold()</c> for the characters that matter in German text.</summary>
    public static string Casefold(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
#pragma warning disable CA1308 // Case folding is lower case by definition; it must match Python's casefold.
        var lower = value.ToLowerInvariant();
#pragma warning restore CA1308
        if (!lower.Any(c => c is 'ß' or 'ſ' or 'ς' or 'µ' or (>= '\uFB00' and <= '\uFB06')))
            return lower;
        return lower
            .Replace("ß", "ss", StringComparison.Ordinal)
            .Replace("ſ", "s", StringComparison.Ordinal)
            .Replace("ς", "σ", StringComparison.Ordinal)
            .Replace("µ", "μ", StringComparison.Ordinal)
            .Replace("\uFB00", "ff", StringComparison.Ordinal)
            .Replace("\uFB01", "fi", StringComparison.Ordinal)
            .Replace("\uFB02", "fl", StringComparison.Ordinal)
            .Replace("\uFB03", "ffi", StringComparison.Ordinal)
            .Replace("\uFB04", "ffl", StringComparison.Ordinal)
            .Replace("\uFB05", "st", StringComparison.Ordinal)
            .Replace("\uFB06", "st", StringComparison.Ordinal);
    }

    /// <summary>Number of Unicode code points, as Python's <c>len</c> counts them.</summary>
    public static int Length(string value) => value.EnumerateRunes().Count();

    /// <summary>Words as Python's <c>re.findall(r'\w+', s)</c> finds them.</summary>
    public static IEnumerable<string> Words(string value) =>
        Regex.Matches(value, @"\w+", Options, RegexTimeout).Select(m => m.Value);

    public static bool IsMatch(string input, string pattern, RegexOptions options = RegexOptions.None) =>
        Regex.IsMatch(input, pattern, options | Options, RegexTimeout);

    public static Match Match(string input, string pattern, RegexOptions options = RegexOptions.None) =>
        Regex.Match(input, pattern, options | Options, RegexTimeout);

    public static MatchCollection Matches(string input, string pattern, RegexOptions options = RegexOptions.None) =>
        Regex.Matches(input, pattern, options | Options, RegexTimeout);

    /// <summary>Python <c>re.fullmatch</c>: the whole input must match.</summary>
    public static Match FullMatch(string input, string pattern) =>
        Regex.Match(input, @"\A(?:" + pattern + @")\z", Options, RegexTimeout);

    public static string[] Split(string input, string pattern) => Regex.Split(input, pattern, Options, RegexTimeout);

    public static string Replace(string input, string pattern, string replacement) =>
        Regex.Replace(input, pattern, replacement, Options, RegexTimeout);

    /// <summary>Escapes text for a pattern, like Python's <c>re.escape</c>.</summary>
    public static string Escape(string value) => Regex.Escape(value);

    /// <summary>Python <c>str.isspace()</c>, which also counts the separators U+001C to U+001F.</summary>
    static bool IsPythonSpace(char c) => char.IsWhiteSpace(c) || c is >= '\u001C' and <= '\u001F';

    /// <summary>The integer value of a run of ASCII digits, without leading zeros (Python <c>str(int(s))</c>).</summary>
    public static string WithoutLeadingZeros(string digits)
    {
        var trimmed = digits.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    public static int ParseInt(string digits) => int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
}
