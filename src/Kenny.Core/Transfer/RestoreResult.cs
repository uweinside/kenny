namespace Kenny.Core.Transfer;

/// <summary>A completed restore, kept in the database so that it survives a restart.</summary>
public sealed record RestoreResult(Guid ExportId, DateTimeOffset Completed, long Documents, long Files, long Bytes);
