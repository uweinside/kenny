namespace Kenny.Core.Jobs;

/// <summary>A committed source page and the file revision used to refresh its preview on rescan.</summary>
public sealed record CapturedPage(int Number, long Version, bool HasImage);
