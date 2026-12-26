using Kenny.Core.Rules;

namespace Kenny.Core.Jobs;

/// <summary>
/// The values the person in the review sets, saved as <see cref="JobFolders.ReviewDraft"/> in the job folder (never in the
/// job store: titles and summaries are document content). Labels are names; the archive (phase 3) resolves them.
/// </summary>
public sealed class ReviewDraft
{
    /// <summary>The saved revision. Saving starts with the revision loaded by this browser and increments it atomically.</summary>
    public int Revision { get; set; }

    public string Title { get; set; } = "";

    /// <summary>Issue date as <c>YYYY-MM-DD</c>, or empty.</summary>
    public string Date { get; set; } = "";

    public string Correspondent { get; set; } = "";
    public string DocumentType { get; set; } = "";
    public List<string> Tags { get; init; } = [];

    /// <summary>
    /// The tags Kenny has put in front of the reviewer, filled in or suggested; the track record counts only these.
    /// Null in a draft saved before this was recorded.
    /// </summary>
    public List<string>? OfferedTags { get; set; }

    /// <summary>Tags the reviewer removed. Kenny does not fill them in again.</summary>
    public List<string> RejectedTags { get; init; } = [];

    /// <summary>One entry per custom field of <c>context.json</c>; an empty value is not written.</summary>
    public List<DraftField> Fields { get; init; } = [];

    public string Summary { get; set; } = "";

    /// <summary>
    /// Takes in what a tagging run proposes: tags to fill in join the draft unless the reviewer removed them, and all are
    /// noted as offered. True when the draft changed.
    /// </summary>
    public bool Offer(ReviewResult? review)
    {
        if (review is null || OfferedTags is null)
            return false;
        var changed = false;
        foreach (var check in review.Checks.Where(c => c.Target.Kind == TargetKind.Tag && c.Grade is ValueGrade.Review or ValueGrade.HeldBack))
        {
            if (check.Grade == ValueGrade.Review && !Tags.Contains(check.Value) && !RejectedTags.Contains(check.Value))
            {
                Tags.Add(check.Value);
                changed = true;
            }
            if (!OfferedTags.Contains(check.Value))
            {
                OfferedTags.Add(check.Value);
                changed = true;
            }
        }
        return changed;
    }
}

/// <summary>A custom field value as the person enters it (<c>EUR123.45</c>, <c>YYYY-MM-DD</c>).</summary>
public sealed class DraftField
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}
