namespace Kenny.Core.Transfer;

/// <summary>A finished export that can be downloaded until it expires.</summary>
public sealed record ExportInfo(Guid Id, string FileName, DateTimeOffset Created, DateTimeOffset Expires, long Documents, long Files, long Bytes);
