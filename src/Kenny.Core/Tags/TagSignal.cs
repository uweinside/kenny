namespace Kenny.Core.Tags;

/// <summary>The independent positive signal that spoke for a tag proposal.</summary>
public enum TagSignal
{
    /// <summary>The tagging request said the rule applies.</summary>
    Model,
    /// <summary>An alias or identifier of one of the tag's subjects occurs in the OCR text.</summary>
    Text,
    /// <summary>An earlier visible accepted document with similar metadata carries the tag.</summary>
    Precedent,
}
