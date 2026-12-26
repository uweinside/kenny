namespace Kenny.Core.Jobs;

/// <summary>The last scanner and preset used to start a capture.</summary>
public sealed record CaptureSelection(string Scanner, string Preset);
