namespace Kenny.Core.Rules;

public enum TargetKind
{
    Date,
    Correspondent,
    DocumentType,
    Field,
    Tag,
}

/// <summary>What a checked value is for: date, correspondent, type, a custom field or a tag (with its name).</summary>
public sealed record ReviewTarget(TargetKind Kind, string Name)
{
    public static readonly ReviewTarget Date = new(TargetKind.Date, "");
    public static readonly ReviewTarget Correspondent = new(TargetKind.Correspondent, "");
    public static readonly ReviewTarget DocumentType = new(TargetKind.DocumentType, "");

    public static ReviewTarget Field(string name) => new(TargetKind.Field, name);
    public static ReviewTarget Tag(string name) => new(TargetKind.Tag, name);

    /// <summary>OmNom's label for the target, also used to tell values apart: <c>Datum</c>, <c>Korrespondent</c>, <c>Typ</c>, the field name, <c>Tag …</c>.</summary>
    public string Key => Kind switch
    {
        TargetKind.Date => "Datum",
        TargetKind.Correspondent => "Korrespondent",
        TargetKind.DocumentType => "Typ",
        TargetKind.Tag => "Tag " + Name,
        _ => Name,
    };
}
