using Kenny.Core.Configuration;

namespace Kenny.Core.Settings;

/// <summary>
/// The general settings that can be changed in the UI. A null value means "not set here": the value from the configuration
/// files (or environment) applies, so a later change to those defaults still takes effect.
/// </summary>
public sealed record GeneralSettings
{
    public string? DateFormat { get; init; }
    public string? TimeFormat { get; init; }
    public decimal? DailyLimitUsd { get; init; }
    public int? RetentionDays { get; init; }
    public int? SessionDays { get; init; }

    /// <summary>The general values of <paramref name="options"/>, every one set.</summary>
    public static GeneralSettings From(KennyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new()
        {
            DateFormat = options.Display.DateFormat,
            TimeFormat = options.Display.TimeFormat,
            DailyLimitUsd = options.Mistral.DailyLimitUsd,
            RetentionDays = options.Jobs.RetentionDays,
            SessionDays = options.SignIn.SessionDays,
        };
    }

    /// <summary>Writes the values that are set into <paramref name="options"/>.</summary>
    public void ApplyTo(KennyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (DateFormat is not null)
            options.Display.DateFormat = DateFormat;
        if (TimeFormat is not null)
            options.Display.TimeFormat = TimeFormat;
        if (DailyLimitUsd is { } limit)
            options.Mistral.DailyLimitUsd = limit;
        if (RetentionDays is { } retention)
            options.Jobs.RetentionDays = retention;
        if (SessionDays is { } session)
            options.SignIn.SessionDays = session;
    }

    /// <summary>These settings with every value that equals the default left unset.</summary>
    public GeneralSettings WithoutDefaults(GeneralSettings defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        return new()
        {
            DateFormat = DateFormat == defaults.DateFormat ? null : DateFormat,
            TimeFormat = TimeFormat == defaults.TimeFormat ? null : TimeFormat,
            DailyLimitUsd = DailyLimitUsd == defaults.DailyLimitUsd ? null : DailyLimitUsd,
            RetentionDays = RetentionDays == defaults.RetentionDays ? null : RetentionDays,
            SessionDays = SessionDays == defaults.SessionDays ? null : SessionDays,
        };
    }
}
