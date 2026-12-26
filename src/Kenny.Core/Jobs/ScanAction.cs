namespace Kenny.Core.Jobs;

/// <summary>What the next scan of a job does with its pages.</summary>
public enum ScanAction
{
    /// <summary>Append the new pages (next page, or another feeder batch after a jam).</summary>
    Next,

    /// <summary>Replace the last page (page by page only).</summary>
    Rescan,
}
