namespace Kenny.Core.Jobs;

/// <summary>What happened when the reviewer asked to move on in the review queue.</summary>
public enum ReviewQueueOutcome
{
    /// <summary>The draft was committed (and accepted, for <c>Accept &amp; next</c>); <see cref="ReviewQueueStep.NextId"/> is the next review.</summary>
    Advanced,

    /// <summary>The draft was committed (and accepted), and no other review is ready.</summary>
    Finished,

    /// <summary>The draft could not be written. The browser keeps its edits and stays on the job.</summary>
    SaveFailed,

    /// <summary>Another browser saved a newer revision or the job left the review. The browser keeps its edits.</summary>
    Conflict,

    /// <summary>The saved draft has problems that stop <c>Accept</c>; see <see cref="ReviewQueueStep.Problems"/>.</summary>
    Invalid,

    /// <summary>The job runner refused the acceptance; see <see cref="ReviewQueueStep.Command"/>.</summary>
    Refused,
}

/// <summary>
/// The result of a queue action. Only <see cref="ReviewQueueOutcome.Advanced"/> and <see cref="ReviewQueueOutcome.Finished"/>
/// allow the browser to leave the job; every other outcome blocks advancing.
/// </summary>
public sealed record ReviewQueueStep(
    ReviewQueueOutcome Outcome,
    string? NextId = null,
    IReadOnlyList<DraftProblem>? Problems = null,
    JobCommandResult? Command = null)
{
    public bool CanLeave => Outcome is ReviewQueueOutcome.Advanced or ReviewQueueOutcome.Finished;
}
