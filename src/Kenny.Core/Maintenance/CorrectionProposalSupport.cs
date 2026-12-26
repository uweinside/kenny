namespace Kenny.Core.Maintenance;

/// <summary>Relevant accepted examples and explicit rules for one metadata proposal.</summary>
public sealed record CorrectionProposalSupport(
    IReadOnlyList<CorrectionExample> Examples,
    IReadOnlyList<ExplicitCorrectionRule> Rules)
{
    /// <summary>An empty support set, used when no accessible correction is relevant.</summary>
    public static CorrectionProposalSupport Empty { get; } = new([], []);
}
