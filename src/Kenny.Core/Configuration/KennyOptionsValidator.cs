using System.Globalization;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Configuration;

/// <summary>
/// Refuses a configuration that breaks the owner's rules, so that kenny does not start with it.
/// The OCR rules follow decision 18 in docs/design.md: Mistral OCR before retention is confirmed
/// only with test documents.
/// </summary>
public sealed class KennyOptionsValidator : IValidateOptions<KennyOptions>
{
    public ValidateOptionsResult Validate(string? name, KennyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = Check(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    public static IReadOnlyList<string> Check(KennyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        var paperless = options.Paperless;
        var ocr = options.Ocr;

        if (string.IsNullOrWhiteSpace(options.SignIn.KeyFolder))
            errors.Add("Kenny:SignIn:KeyFolder is required: the keys that encrypt the sign-in cookie live there.");

        if (options.SignIn.SessionDays is < 1 or > 365)
            errors.Add("Kenny:SignIn:SessionDays must be between 1 and 365.");

        if (!IsHttpUrl(paperless.Url))
            errors.Add("Kenny:Paperless:Url must be an absolute http or https address.");

        if (ocr.Engine == OcrEngine.Mistral && !ocr.MistralRetentionConfirmed)
            errors.Add("Kenny:Ocr:Engine 'Mistral' needs Kenny:Ocr:MistralRetentionConfirmed=true. Use 'Compare' with test documents until Mistral has confirmed retention for OCR.");

        if (ocr.Engine == OcrEngine.Compare && !ocr.MistralRetentionConfirmed && !ocr.TestDocumentsOnly)
            errors.Add("Kenny:Ocr:Engine 'Compare' without confirmed retention needs Kenny:Ocr:TestDocumentsOnly=true.");


        if (options.Mistral.DailyLimitUsd is < 0 or > MaxDailyLimitUsd)
            errors.Add($"Kenny:Mistral:DailyLimitUsd must be between 0 and {MaxDailyLimitUsd}.");
        if (options.Mistral.OcrPricePerPageUsd <= 0)
            errors.Add("Kenny:Mistral:OcrPricePerPageUsd must be positive, so the spending limits work.");
        if (string.IsNullOrWhiteSpace(options.Mistral.EmbeddingModel))
            errors.Add("Kenny:Mistral:EmbeddingModel is required.");
        if (options.Mistral.EmbeddingDimensions != 1024)
            errors.Add("Kenny:Mistral:EmbeddingDimensions must be 1024.");
        if (options.Mistral.EmbeddingPricePerMillionUsd <= 0)
            errors.Add("Kenny:Mistral:EmbeddingPricePerMillionUsd must be positive, so the spending limits work.");
        if (!IsHttpUrl(options.Mistral.Url))
            errors.Add("Kenny:Mistral:Url must be an absolute http or https address.");
        if (options.Enhancement.BlankDarkShare is < 0 or >= 1)
            errors.Add("Kenny:Enhancement:BlankDarkShare must be at least 0 and below 1.");

        foreach (var scanner in options.Scanners)
        {
            if (string.IsNullOrWhiteSpace(scanner.Name))
                errors.Add("Every entry of Kenny:Scanners needs a Name.");
            if (!IsHttpUrl(scanner.Url))
                errors.Add($"Scanner '{scanner.Name}': Url must be an absolute http or https address.");
        }
        foreach (var duplicate in options.Scanners.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Scanner name '{duplicate.Key}' is used more than once.");

        if (options.Presets.Count == 0)
            errors.Add("Kenny:Presets needs at least one preset.");
        foreach (var preset in options.Presets)
        {
            if (string.IsNullOrWhiteSpace(preset.Id))
                errors.Add("Every entry of Kenny:Presets needs an Id.");
            if (preset.Resolution is < 75 or > 1200)
                errors.Add($"Preset '{preset.Id}': resolution {preset.Resolution} is outside 75–1200 dpi.");
            if (!string.Equals(preset.Size, "A4", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Preset '{preset.Id}': only the size A4 is supported.");
        }
        foreach (var duplicate in options.Presets.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Preset id '{duplicate.Key}' is used more than once.");

        if (!IsDateFormat(options.Display.DateFormat))
            errors.Add("Kenny:Display:DateFormat must be a .NET date format that shows day, month and year, such as dd.MM.yyyy.");
        if (!IsTimeFormat(options.Display.TimeFormat))
            errors.Add("Kenny:Display:TimeFormat must be a .NET time format, such as HH:mm.");

        if (string.IsNullOrWhiteSpace(options.Jobs.Folder))
            errors.Add("Kenny:Jobs:Folder is required.");
        if (options.Jobs.RetentionDays is < 1 or > 365)
            errors.Add("Kenny:Jobs:RetentionDays must be between 1 and 365.");
        if (string.IsNullOrWhiteSpace(options.Archive.Folder))
            errors.Add("Kenny:Archive:Folder is required.");
        else if (!string.IsNullOrWhiteSpace(options.Jobs.Folder)
            && (IsSameOrChild(options.Archive.Folder, options.Jobs.Folder)
                || IsSameOrChild(options.Jobs.Folder, options.Archive.Folder)))
            errors.Add("Kenny:Archive:Folder must be separate from Kenny:Jobs:Folder.");
        if (options.Jobs.PdfMaxBytes is < 1 or > 1_000_000_000)
            errors.Add("Kenny:Jobs:PdfMaxBytes must be between 1 and 1000000000.");
        if (options.Jobs.PdfMaxFiles is < 1 or > 100)
            errors.Add("Kenny:Jobs:PdfMaxFiles must be between 1 and 100.");
        if (options.Jobs.PdfMaxPages is < 1 or > 10_000)
            errors.Add("Kenny:Jobs:PdfMaxPages must be between 1 and 10000.");
        if (string.IsNullOrWhiteSpace(options.Archive.Folder))
            errors.Add("Kenny:Archive:Folder is required.");
        else if (!string.IsNullOrWhiteSpace(options.Jobs.Folder)
            && (IsSameOrChild(options.Archive.Folder, options.Jobs.Folder)
                || IsSameOrChild(options.Jobs.Folder, options.Archive.Folder)))
            errors.Add("Kenny:Archive:Folder must be separate from Kenny:Jobs:Folder.");
        if (string.IsNullOrWhiteSpace(options.Transfer.Folder))
            errors.Add("Kenny:Transfer:Folder is required.");
        else if (new[] { options.Jobs.Folder, options.Archive.Folder }.Any(folder => !string.IsNullOrWhiteSpace(folder)
            && (IsSameOrChild(options.Transfer.Folder, folder) || IsSameOrChild(folder, options.Transfer.Folder))))
            errors.Add("Kenny:Transfer:Folder must be separate from Kenny:Jobs:Folder and Kenny:Archive:Folder.");
        if (options.Transfer.RetentionHours is < 1 or > 8760)
            errors.Add("Kenny:Transfer:RetentionHours must be between 1 and 8760.");
        if (options.Transfer.MaxArchiveGb is < 1 or > 1_000_000)
            errors.Add("Kenny:Transfer:MaxArchiveGb must be between 1 and 1000000.");
        if (options.Transfer.MaxFiles < 1)
            errors.Add("Kenny:Transfer:MaxFiles must be positive.");
        errors.AddRange(CheckDatabase(options.Database));

        return errors;
    }

    /// <summary>
    /// The database settings on their own: the start-up check runs them before the options can be built, because building
    /// the options reads the settings from the database.
    /// </summary>
    public static IReadOnlyList<string> CheckDatabase(DatabaseOptions database)
    {
        ArgumentNullException.ThrowIfNull(database);
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(database.Host))
            errors.Add("Kenny:Database:Host is required.");
        if (database.Port is < 1 or > 65535)
            errors.Add("Kenny:Database:Port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(database.Name))
            errors.Add("Kenny:Database:Name is required.");
        if (string.IsNullOrWhiteSpace(database.User))
            errors.Add("Kenny:Database:User is required.");
        if (string.IsNullOrWhiteSpace(database.PasswordFile))
            errors.Add("Kenny:Database:PasswordFile is required: the database password is read from it.");
        return errors;
    }

    /// <summary>A guard against a typo such as 1000 for 10.00; far above any day of scanning.</summary>
    public const decimal MaxDailyLimitUsd = 1000;

    /// <summary>
    /// A .NET date format that shows day, month and year. Sample dates have to survive formatting and parsing back.
    /// Parsing fills a missing year with the current one, so the samples lie in two other years; day and month differ,
    /// so a format that drops or swaps them fails too.
    /// </summary>
    public static bool IsDateFormat(string format) =>
        IsTimeFormat(format) && new[] { new DateTime(1999, 12, 26), new DateTime(2061, 3, 7) }.All(sample =>
            DateTime.TryParseExact(sample.ToString(format, CultureInfo.InvariantCulture), format, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var back) && back.Date == sample);

    /// <summary>A .NET format that formats a time without an error.</summary>
    public static bool IsTimeFormat(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return false;
        try
        {
            _ = DateTime.UnixEpoch.ToString(format, CultureInfo.InvariantCulture);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    static bool IsSameOrChild(string path, string parent)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(path));
        return relative == "." || relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
