namespace Kenny.Core.Jobs;

/// <summary>The step a job in <see cref="JobState.Processing"/> is at, for the job page.</summary>
public enum ProcessingStep
{
    Waiting,
    Enhancing,
    Tesseract,
    MistralOcr,
    Analysing,
}
