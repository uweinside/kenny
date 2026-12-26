namespace Kenny.Core.Transfer;

/// <summary>
/// An archive on its way to this Kenny, or complete. Name, size and modification time identify the file on the person's
/// computer, so choosing the same file again continues where the upload stopped.
/// </summary>
public sealed record UploadInfo(Guid Id, string FileName, long Bytes, long LastModified, DateTimeOffset Started, long Received = 0)
{
    public bool IsComplete => Received == Bytes;
}
