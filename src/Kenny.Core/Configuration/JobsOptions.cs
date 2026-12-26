namespace Kenny.Core.Configuration;

public sealed class JobsOptions
{
    /// <summary>One private folder per job lives here (page images, PDF, OCR text, AI result).</summary>
    public string Folder { get; set; } = "/data/jobs";

    /// <summary>Unfinished jobs are deleted after this many days (decision 16).</summary>
    public int RetentionDays { get; set; } = 14;

    /// <summary>Largest accepted upload, per PDF.</summary>
    public int PdfMaxBytes { get; set; } = 100 * 1024 * 1024;

    /// <summary>Most PDF files accepted in one request.</summary>
    public int PdfMaxFiles { get; set; } = 25;

    /// <summary>Most pages in one uploaded PDF.</summary>
    public int PdfMaxPages { get; set; } = 500;
}
