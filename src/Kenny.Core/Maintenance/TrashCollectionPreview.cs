namespace Kenny.Core.Maintenance;

/// <summary>
/// What a garbage collection would remove, as counts only. <see cref="LatestTrashedAt"/> goes back with the run so it
/// can refuse when the trash changed in between.
/// </summary>
public sealed record TrashCollectionPreview(int Documents, int Jobs, int Leftovers, DateTimeOffset? LatestTrashedAt)
{
    public bool HasWork => Documents > 0 || Leftovers > 0;
}
