namespace Kenny.Core.Documents;

/// <summary>Originals are input bytes; previews and archive PDFs are derivatives.</summary>
public enum DocumentAssetKind
{
    Original,
    ArchivePdf,
    Preview,
}
