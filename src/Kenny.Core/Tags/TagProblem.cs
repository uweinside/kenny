namespace Kenny.Core.Tags;

/// <summary>Why a tag was not saved or removed.</summary>
public enum TagProblem
{
    NameMissing,
    NameTooLong,
    /// <summary>Another tag has the name.</summary>
    NameTaken,
    RuleTooLong,
    /// <summary>A subject has no name, a name or term is too long, or there are too many subjects or terms.</summary>
    SubjectInvalid,
    /// <summary>The tag was removed in the meantime.</summary>
    NotFound,
    /// <summary>The tag was changed after the form loaded it.</summary>
    Changed,
    /// <summary>A document still carries the tag.</summary>
    InUse,
}
