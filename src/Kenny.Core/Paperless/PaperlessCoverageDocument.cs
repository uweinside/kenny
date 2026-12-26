namespace Kenny.Core.Paperless;

/// <summary>A document from an independent export, with the SHA-256 of its original bytes.</summary>
public sealed record PaperlessCoverageDocument(PaperlessDocument Document, string OriginalSha256);
