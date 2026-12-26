using Kenny.Core.Ai;
using Kenny.Core.Tags;

namespace Kenny.Core.Rules;

/// <summary>How a checked value is treated.</summary>
public enum ValueGrade
{
    /// <summary>Texttreffer: proposed, quotation found word for word.</summary>
    TextMatch,
    /// <summary>Prüfen: proposed, but a person should look.</summary>
    Review,
    /// <summary>Zurückgestellt: held back, offered to the reviewer with its reason.</summary>
    HeldBack,
    /// <summary>Manuell: only a person sets it.</summary>
    Manual,
}

/// <summary>How much attention the document needs in the review (OmNom's <c>Prüfung</c> column).</summary>
public enum ReviewStatus
{
    /// <summary>Vorschlag: no remarks that need a decision.</summary>
    Proposal,
    /// <summary>Kurz prüfen: a quick look at a value or a missing date.</summary>
    QuickReview,
    /// <summary>Prüfen: correspondent or type missing, an open decision, conflicting values or an unreadable document.</summary>
    NeedsReview,
}

/// <summary>One value the model proposed and what the checks made of it.</summary>
public sealed record ValueCheck(
    ReviewTarget Label,
    string Value,
    string Quote,
    EvidenceGrade Evidence,
    ReviewTarget Target,
    ValueGrade Grade,
    ReviewReason? Reason,
    string? Detail = null,
    IReadOnlyList<TagSignal>? Signals = null,
    TaggingVerdictKind? Verdict = null);

public enum ReviewNoteKind
{
    /// <summary>A value with a reason: held back or marked for review.</summary>
    Value,
    /// <summary>The title may contain a document number.</summary>
    TitleHasDocumentNumber,
    /// <summary>Date, correspondent or type is missing.</summary>
    Missing,
    /// <summary>The model's own remark (<c>unsicher</c>), German text.</summary>
    Uncertain,
}

public sealed record ReviewNote(ReviewNoteKind Kind, ReviewTarget? Target = null, ReviewReason? Reason = null, string? Text = null);

/// <summary>The values the checks accept as proposals, before the person in the review decides.</summary>
public sealed record ProposedValues(
    string? Date,
    string? Correspondent,
    string? DocumentType,
    IReadOnlyList<KeyValuePair<string, string>> Fields,
    IReadOnlyList<string> Tags);

public sealed record ReviewResult(
    ProposedValues Proposed,
    IReadOnlyList<ValueCheck> Checks,
    IReadOnlyList<ReviewNote> Notes,
    ReviewStatus Status,
    string? Decision,
    bool Unreadable);
