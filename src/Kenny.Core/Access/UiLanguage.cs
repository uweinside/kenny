namespace Kenny.Core.Access;

/// <summary>The UI languages supported by Kenny.</summary>
public static class UiLanguage
{
    public const string English = "en";
    public const string German = "de";

    public static bool IsSupported(string? language) =>
        string.Equals(language, English, StringComparison.Ordinal)
        || string.Equals(language, German, StringComparison.Ordinal);
}
