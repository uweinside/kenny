namespace Kenny.Core.Tags;

/// <summary>What Kenny does with a tag its definition speaks for (docs/design.md, "Tags").</summary>
public enum TagMode
{
    /// <summary>The tag is filled into the review draft.</summary>
    Prefill,
    /// <summary>The tag is offered beside the tags field and taken over by the reviewer.</summary>
    Suggest,
    /// <summary>Only a person sets the tag; Kenny never proposes it.</summary>
    Manual,
}
