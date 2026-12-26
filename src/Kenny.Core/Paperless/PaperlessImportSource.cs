namespace Kenny.Core.Paperless;

/// <summary>A complete synthetic or exported Paperless source, with access to original bytes and no write capability.</summary>
public interface IPaperlessImportSource
{
    /// <summary>Returns the independent export projection used by P1 and P2.</summary>
    PaperlessCoverageSource Export();

    /// <summary>Opens one original file. The importer owns the returned stream.</summary>
    Task<PaperlessImportOriginal> OpenOriginalAsync(int sourceId, CancellationToken cancellationToken);
}

/// <summary>Original bytes and the media type supplied by the source, never inferred by Kenny.</summary>
public sealed record PaperlessImportOriginal(string MediaType, Stream Content);
