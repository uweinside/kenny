namespace Kenny.Core.Transfer;

/// <summary>The upload as it is stored now. Neither an upload nor a failure means that the caller may not do this.</summary>
public sealed record UploadResult(UploadInfo? Upload, TransferFailure? Failure = null);
