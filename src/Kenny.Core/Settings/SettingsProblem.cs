namespace Kenny.Core.Settings;

/// <summary>Why a change on a settings page was not saved. The UI words them.</summary>
public enum SettingsProblem
{
    DateFormat,
    TimeFormat,
    DailyLimit,
    RetentionDays,
    SessionDays,
    InvalidConfiguration,
    ArchiveContextInvalid,
    ArchiveExportNotWritable,
    ArchiveVocabularyInUse,
}
