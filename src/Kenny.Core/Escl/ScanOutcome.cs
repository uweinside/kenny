namespace Kenny.Core.Escl;

/// <summary>The result of one scan job: the pages received and, if it ended early, why.</summary>
public sealed record ScanOutcome(int Pages, ScanProblem? Problem)
{
    public bool Succeeded => Problem is null;
}
