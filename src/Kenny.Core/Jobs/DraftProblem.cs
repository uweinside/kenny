using Kenny.Core.Rules;

namespace Kenny.Core.Jobs;

public enum DraftProblemKind
{
    TitleMissing,
    TitleTooLong,
    DateInvalid,

    /// <summary>A correspondent, type or tag name over 128 characters; <see cref="DraftProblem.Name"/> says which.</summary>
    NameTooLong,

    /// <summary>A custom field value does not fit its type; see <see cref="DraftProblem.FieldProblem"/>.</summary>
    FieldInvalid,
}

/// <summary>Why a draft cannot be accepted as it is. <see cref="Name"/> is a field or label name, never a value.</summary>
public sealed record DraftProblem(DraftProblemKind Kind, string? Name = null, FieldValueProblem? FieldProblem = null);
