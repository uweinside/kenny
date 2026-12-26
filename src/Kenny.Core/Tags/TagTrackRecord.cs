namespace Kenny.Core.Tags;

/// <summary>
/// Outcomes in the most recent reviews visible to one signed-in account. Counts never contain OCR or quotations.
/// </summary>
public sealed record TagTrackRecord(
    int TagId,
    string Name,
    TagMode StoredMode,
    TagMode EffectiveMode,
    int PrefillKept,
    int PrefillRemoved,
    int SuggestKept,
    int SuggestRemoved,
    int AddedByHand,
    bool Demoted,
    decimal? PrefillRemovalRate,
    IReadOnlyList<TagTrackDisagreement> Disagreements)
{
    public int PrefillProposals => PrefillKept + PrefillRemoved;
    public int SuggestProposals => SuggestKept + SuggestRemoved;
}
