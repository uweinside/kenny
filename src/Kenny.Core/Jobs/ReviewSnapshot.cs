using Kenny.Core.Ai;
using Kenny.Core.Imaging;
using Kenny.Core.Rules;

namespace Kenny.Core.Jobs;

/// <summary>
/// Everything the review screen shows for one job, read in one go so the queue can load the next review ahead of time.
/// <see cref="Draft"/> is this browser's working copy; <see cref="DraftStatus"/> says whether creating it could be saved.
/// <see cref="TagNames"/> are the archive's tags a person can assign.
/// </summary>
public sealed record ReviewSnapshot(
    Job Job,
    IReadOnlyList<EnhancedPage> Pages,
    string? EmbeddedText,
    string? TesseractText,
    string? MistralText,
    Proposal? Proposal,
    ArchiveContext? Context,
    IReadOnlyList<string> TagNames,
    ReviewDraft Draft,
    DraftSaveStatus DraftStatus);
