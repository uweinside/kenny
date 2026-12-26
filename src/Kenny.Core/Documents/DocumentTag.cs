using Kenny.Core.Tags;

namespace Kenny.Core.Documents;

/// <summary>
/// An archive tag shared by documents, with what the user told Kenny about it (<see cref="TagDefinition"/>). A tag
/// without a rule or subjects is plain vocabulary: people assign it, Kenny does not propose it.
/// </summary>
public sealed class DocumentTag
{
    public int Id { get; init; }
    public required string Name { get; set; }
    public string Rule { get; set; } = "";
    public string Exclusion { get; set; } = "";
    public TagReach Reach { get; set; }
    public TagMode Mode { get; set; }
    /// <summary>The start of the current rule's track record.</summary>
    public DateTimeOffset DefinitionChanged { get; set; }
    public IList<DocumentTagSubject> Subjects { get; } = new List<DocumentTagSubject>();
}
