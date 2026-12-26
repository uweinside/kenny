namespace Kenny.Core.Jobs;

/// <summary>A privacy-safe report for one repeatable pass over accepted jobs.</summary>
public sealed record DoneJobBackfillReport(IReadOnlyList<DoneJobBackfillReport.Entry> Entries)
{
    public int DoneJobs => Entries.Count;
    public int Filed => Entries.Count(entry => entry.Outcome == FilingOutcome.Filed);
    public int AlreadyFiled => Entries.Count(entry => entry.Outcome == FilingOutcome.AlreadyFiled);
    public int PermanentlyDeleted => Entries.Count(entry => entry.Outcome == FilingOutcome.PermanentlyDeleted);
    public int Skipped => Entries.Count(entry => entry.Outcome == FilingOutcome.Skipped);
    public int Issues => Entries.Sum(entry => entry.Issues.Count);

    /// <summary>The result for one Done job. IDs and field or artifact names are the only identifiers exposed.</summary>
    public sealed record Entry(string JobId, FilingOutcome Outcome, Guid? DocumentId, IReadOnlyList<Issue> Issues);

    /// <summary>One known gap in an accepted job; <see cref="Artifact"/> is never document content.</summary>
    public sealed record Issue(IssueSeverity Severity, string Code, string Artifact);

    public enum FilingOutcome
    {
        Filed,
        AlreadyFiled,
        PermanentlyDeleted,
        Skipped,
    }

    public enum IssueSeverity
    {
        Required,
        Missing,
    }
}
