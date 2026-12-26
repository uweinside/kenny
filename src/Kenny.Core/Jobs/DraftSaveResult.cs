namespace Kenny.Core.Jobs;

/// <summary>The possible outcomes of saving a review draft.</summary>
public enum DraftSaveStatus
{
    /// <summary>The draft was stored and its revision advanced.</summary>
    Saved,

    /// <summary>A different browser saved a newer revision first.</summary>
    Conflict,

    /// <summary>The draft could not be written.</summary>
    Failed,
}

/// <summary>The observable result of saving a review draft. A conflict leaves the newer stored draft untouched.</summary>
public sealed record DraftSaveResult(DraftSaveStatus Status, ReviewDraft? Current = null);
