namespace Kenny.Core.Tags;

/// <summary>How closely a document must concern one of a tag's subjects.</summary>
public enum TagReach
{
    /// <summary>A subject is directly concerned, for example as recipient, insured person or contract partner.</summary>
    Direct,
    /// <summary>A subject is mentioned anywhere in the document.</summary>
    Mentioned,
}
