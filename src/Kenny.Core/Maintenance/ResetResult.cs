namespace Kenny.Core.Maintenance;

/// <summary>Outcome of an administrator's data reset request.</summary>
public enum ResetResult
{
    Completed,
    Busy,
    Refused,
    Failed,
}
