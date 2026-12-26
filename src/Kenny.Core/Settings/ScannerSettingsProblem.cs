namespace Kenny.Core.Settings;

/// <summary>Why a scanner setup operation was refused.</summary>
public enum ScannerSettingsProblem
{
    InvalidAddress,
    InvalidName,
    DuplicateName,
    DuplicateAddress,
    Changed,
    InUse,
    InvalidConfiguration,
}
