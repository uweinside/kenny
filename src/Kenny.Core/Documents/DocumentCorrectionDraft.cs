using Kenny.Core.Jobs;

namespace Kenny.Core.Documents;

/// <summary>The editable metadata fields for an archive document, after a person confirms a correction.</summary>
public sealed class DocumentCorrectionDraft
{
    public int Revision { get; init; }
    public ReviewDraft Metadata { get; } = new();
}
