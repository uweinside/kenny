namespace Kenny.Core.Maintenance;

/// <summary>The resumable state of a maintenance review.</summary>
public enum MaintenanceSessionState
{
    Active,
    Stopped,
    Completed,
}

/// <summary>The review state of one ranked suggestion.</summary>
public enum MaintenanceSessionItemState
{
    Pending,
    Applying,
    Decided,
    Failed,
}

/// <summary>The durable human decision for a suggestion.</summary>
public enum MaintenanceSessionDecision
{
    Confirm,
    Skip,
    KeepSeparate,
}

/// <summary>The checkpointed result for one confirmed document correction.</summary>
public enum MaintenanceSessionChangeState
{
    Pending,
    Attempting,
    Changed,
    Recovered,
    Unchanged,
}
