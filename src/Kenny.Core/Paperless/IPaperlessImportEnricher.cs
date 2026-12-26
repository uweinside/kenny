namespace Kenny.Core.Paperless;

/// <summary>Enriches one exported original without modifying the source stream or source metadata.</summary>
public interface IPaperlessImportEnricher
{
    /// <summary>Runs or resumes Kenny OCR and the metadata task for one source key.</summary>
    Task<PaperlessImportEnrichment> EnrichAsync(
        PaperlessImportJob job,
        PaperlessImportPlan.DocumentEntry entry,
        PaperlessImportOriginal original,
        CancellationToken cancellationToken);

    /// <summary>Removes private OCR and provider-reply artifacts after the checkpoint is committed.</summary>
    void Complete(PaperlessImportPlan.DocumentEntry entry);
}
