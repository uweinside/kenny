namespace Kenny.Core.Ai;

/// <summary>The stable, non-content identity of one logical AI task.</summary>
public sealed record AiTaskDefinition(
    string Name,
    AiTaskSource Source,
    int PromptVersion,
    string CheckVersion)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(CheckVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(PromptVersion, 1);
        ArgumentNullException.ThrowIfNull(Source);
        if (Name.Length > 100 || CheckVersion.Length > 32)
            throw new ArgumentException("The task name or check version is too long.");
        if (Source is { JobId: null, DocumentId: null, Source: null })
            throw new ArgumentException("An AI task needs a job, document or source.");
        if (Source.Source is not null
            && (string.IsNullOrWhiteSpace(Source.SourceItemId) || Source.SourcePart is null or < 1))
            throw new ArgumentException("A source task needs an item ID and positive part.", nameof(Source));
        if (Source.JobId?.Length > 32 || Source.Source?.Length > 128 || Source.SourceItemId?.Length > 256)
            throw new ArgumentException("An AI task source identifier is too long.", nameof(Source));
    }
}
