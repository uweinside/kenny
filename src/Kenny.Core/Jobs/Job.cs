using Kenny.Core.Configuration;
using Kenny.Core.Escl;

namespace Kenny.Core.Jobs;

/// <summary>A job's row in the job store: state and metadata, never document content.</summary>
public sealed class Job
{
    /// <summary>32 lower-case hex digits; also the name of the job folder.</summary>
    public required string Id { get; init; }

    /// <summary>Paperless user name of the person who started the job (decision 12: only in kenny).</summary>
    public required string User { get; init; }

    public required string Scanner { get; init; }
    public required string Preset { get; init; }
    public JobSource Source { get; init; }
    public ScanMode Mode { get; init; }
    public JobState State { get; set; }

    /// <summary>A scan of this job is running on the scanner.</summary>
    public bool Scanning { get; set; }

    /// <summary>Why the last scan ended early; null after a complete scan.</summary>
    public ScanProblem? ScanProblem { get; set; }

    public int Pages { get; set; }

    /// <summary>Where processing is; null outside <see cref="JobState.Processing"/>.</summary>
    public ProcessingStep? Step { get; set; }

    /// <summary>Why processing failed; set with <see cref="JobState.Failed"/>.</summary>
    public ProcessingProblem? ProcessingProblem { get; set; }

    /// <summary>Pages the enhancement found blank and left out of the PDF.</summary>
    public int BlankPages { get; set; }

    /// <summary>The engine whose text the AI reads: Mistral when it delivered, otherwise Tesseract.</summary>
    public Documents.PageTextEngine? TextSource { get; set; }

    /// <summary>The user-visible name of an uploaded original, without a path.</summary>
    public string? OriginalFileName { get; init; }

    /// <summary>SHA-256 of exact uploaded source bytes in the private archive original store.</summary>
    public string? OriginalSha256 { get; init; }

    /// <summary>Another intake job already has exactly these original bytes; records remain independent.</summary>
    public bool ExactDuplicate { get; set; }

    /// <summary>Why Mistral OCR gave no text; null when it was not asked or delivered.</summary>
    public Ocr.MistralOcrProblem? MistralProblem { get; set; }

    // Counts for the comparison of the engines (decision 18); no text.
    public int TesseractCharacters { get; set; }
    public long TesseractMs { get; set; }
    public int MistralCharacters { get; set; }
    public int MistralPages { get; set; }
    public long MistralMs { get; set; }

    /// <summary>Why there is no metadata proposal; null when there is one or the step has not run.</summary>
    public Ai.AnalysisProblem? AnalysisProblem { get; set; }

    /// <summary>Why the last tagging run failed, or null when it succeeded or none ran.</summary>
    public Ai.AnalysisProblem? TagProblem { get; set; }

    /// <summary><see cref="Ai.MetadataPrompt.Version"/> of the prompt the proposal came from.</summary>
    public int? PromptVersion { get; set; }

    public int ChatPromptTokens { get; set; }
    public int ChatCompletionTokens { get; set; }
    public long ChatMs { get; set; }

    /// <summary>The user who accepted the job in the review; null before.</summary>
    public string? ReviewedBy { get; set; }

    /// <summary>When the job was accepted.</summary>
    public DateTimeOffset? Reviewed { get; set; }

    /// <summary>The independent archive document filed by acceptance, or null until filing commits.</summary>
    public Guid? DocumentId { get; set; }

    /// <summary>Estimated Mistral cost of this job in millionths of a US dollar.</summary>
    public long CostMicroUsd { get; set; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Updated { get; set; }

    /// <summary>A copy for callers outside the store, so they cannot change tracked state.</summary>
    public Job Copy() => (Job)MemberwiseClone();
}
