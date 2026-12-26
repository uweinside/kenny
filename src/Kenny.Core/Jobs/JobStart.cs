namespace Kenny.Core.Jobs;

/// <summary>The result of starting a job: its ID when it was created, and whether its first scan began.</summary>
public sealed record JobStart(string? JobId, JobCommandResult Result);
