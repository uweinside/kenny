using Kenny.Core.Access;

namespace Kenny.Core.Research;

/// <summary>
/// Retrieves answer evidence inside the authenticated R2 scope without coupling citation validation or the UI to Q1.
/// </summary>
public interface IResearchEvidenceRetriever
{
    Task<ResearchEvidenceSet> RetrieveAsync(
        ResearchWorkspaceState workspace,
        string question,
        SignedInUser? caller,
        CancellationToken cancellationToken);
}
