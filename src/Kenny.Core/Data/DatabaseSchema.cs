namespace Kenny.Core.Data;

/// <summary>How the database's migrations compare with the ones built into this Kenny, by migration name.</summary>
/// <param name="Applied">Applied to the database, oldest first.</param>
/// <param name="Pending">Built into Kenny but not applied yet.</param>
/// <param name="Unknown">Applied to the database but not built into this Kenny: the database is newer.</param>
public sealed record DatabaseSchema(IReadOnlyList<string> Applied, IReadOnlyList<string> Pending, IReadOnlyList<string> Unknown)
{
    public bool IsCurrent => Pending.Count == 0 && Unknown.Count == 0;
}
