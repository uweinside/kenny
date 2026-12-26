namespace Kenny.Core.Ai;

/// <summary>One paid request in the spending ledger: counts and estimated cost, no content.</summary>
public sealed class Cost
{
    public long Id { get; init; }
    public string? JobId { get; init; }
    public Guid? DocumentId { get; init; }
    public string? Source { get; init; }
    public string? SourceItemId { get; init; }
    public int? SourcePart { get; init; }
    public long? TaskRunId { get; init; }
    public string Provider { get; init; } = "Mistral";
    public string Model { get; init; } = "unknown";
    public CostKind Kind { get; init; }
    public DateTimeOffset Time { get; init; }
    public bool Reserved { get; set; }

    /// <summary>Pages for OCR, tokens for chat.</summary>
    public int Units { get; set; }

    /// <summary>Estimated cost in millionths of a US dollar, an integer so sums are exact.</summary>
    public long MicroUsd { get; set; }
}
