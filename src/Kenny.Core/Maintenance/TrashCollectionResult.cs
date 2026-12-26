namespace Kenny.Core.Maintenance;

/// <summary>The counts of a garbage collection run; never titles or content.</summary>
public sealed record TrashCollectionResult(
    TrashCollectionStatus Status,
    int Documents = 0,
    int Jobs = 0,
    int Files = 0,
    int Leftovers = 0);
