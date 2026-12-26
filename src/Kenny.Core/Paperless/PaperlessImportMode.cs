namespace Kenny.Core.Paperless;

/// <summary>How Paperless metadata is mapped when an original is filed in Kenny.</summary>
public enum PaperlessImportMode
{
    /// <summary>Files supported Paperless metadata exactly as exported.</summary>
    Exact,

    /// <summary>Reruns Kenny OCR and AI metadata analysis while retaining Paperless tags and custom fields.</summary>
    AiMetadata,
}
