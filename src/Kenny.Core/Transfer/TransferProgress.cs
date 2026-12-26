namespace Kenny.Core.Transfer;

/// <summary>How far an operation is. A total of 0 means that it is not known yet.</summary>
public sealed record TransferProgress(TransferPhase Phase, long Documents = 0, long TotalDocuments = 0, long Bytes = 0, long TotalBytes = 0)
{
    /// <summary>The share of the current phase, from 0 to 100, or null while there is nothing to measure.</summary>
    public int? Percent => TotalBytes > 0 ? Share(Bytes, TotalBytes) : TotalDocuments > 0 ? Share(Documents, TotalDocuments) : null;

    static int Share(long done, long total) => (int)Math.Clamp(done * 100.0 / total, 0, 100);
}
