using System.Text.Json;
using Kenny.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Settings;

/// <summary>
/// Checks and saves the settings pages (docs/design.md, "Settings"). A change is saved only when every field is valid and the
/// whole configuration with it passes <see cref="KennyOptionsValidator"/>, so a saved setting never keeps Kenny from starting.
/// </summary>
public sealed partial class SettingsEditor(
    SettingsStore store,
    ArchiveContextStore archiveContext,
    SettingsOverlay overlay,
    IOptionsMonitor<KennyOptions> options,
    ILogger<SettingsEditor> logger)
{
    /// <summary>The general values in effect.</summary>
    public GeneralSettings General => GeneralSettings.From(options.CurrentValue);

    /// <summary>The general values from the configuration files and environment.</summary>
    public GeneralSettings GeneralDefaults => overlay.Defaults;

    public SettingChange? GeneralChange => store.GeneralChange;

    /// <summary>The archive context stored in PostgreSQL, as editable OmNom JSON.</summary>
    public string ArchiveContext => archiveContext.Json;

    /// <summary>Who last changed the archive context in the UI.</summary>
    public SettingChange? ArchiveContextChange => archiveContext.Change;

    public Task<SettingsSaveResult> SaveArchiveContextAsync(string json, string username, CancellationToken cancellationToken) =>
        archiveContext.SaveAsync(json, username, cancellationToken);

    /// <summary>
    /// Saves the general settings. Every value must be set (the page always sends all of them); values that equal the
    /// defaults are stored as unset. <paramref name="username"/> is recorded as the one who changed them.
    /// </summary>
    public async Task<SettingsSaveResult> SaveGeneralAsync(GeneralSettings settings, string username, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = Check(settings);
        if (problems.Count > 0)
            return new(problems);

        var defaults = overlay.Defaults;
        var candidate = Clone(options.CurrentValue);
        defaults.ApplyTo(candidate);
        settings.ApplyTo(candidate);
        if (KennyOptionsValidator.Check(candidate) is { Count: > 0 } errors)
        {
            // The validator's messages name settings, never secrets.
            LogInvalid(string.Join(" ", errors));
            return new([SettingsProblem.InvalidConfiguration]);
        }

        await store.SaveGeneralAsync(settings.WithoutDefaults(defaults), username, cancellationToken).ConfigureAwait(false);
        return SettingsSaveResult.Ok;
    }

    static List<SettingsProblem> Check(GeneralSettings settings)
    {
        var problems = new List<SettingsProblem>();
        if (settings.DateFormat is not { } date || !KennyOptionsValidator.IsDateFormat(date))
            problems.Add(SettingsProblem.DateFormat);
        if (settings.TimeFormat is not { } timeOfDay || !KennyOptionsValidator.IsTimeFormat(timeOfDay))
            problems.Add(SettingsProblem.TimeFormat);
        if (settings.DailyLimitUsd is not (>= 0 and <= KennyOptionsValidator.MaxDailyLimitUsd))
            problems.Add(SettingsProblem.DailyLimit);
        if (settings.RetentionDays is not (>= 1 and <= 365))
            problems.Add(SettingsProblem.RetentionDays);
        if (settings.SessionDays is not (>= 1 and <= 365))
            problems.Add(SettingsProblem.SessionDays);
        return problems;
    }

    // The options are shared; a candidate is checked on a copy.
    internal static KennyOptions Clone(KennyOptions source) =>
        JsonSerializer.Deserialize<KennyOptions>(JsonSerializer.Serialize(source)) ?? new KennyOptions();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Settings not saved, the configuration would be invalid: {Errors}")]
    partial void LogInvalid(string errors);
}
