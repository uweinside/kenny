namespace Kenny.Core.Configuration;

public sealed class MistralOptions
{
    /// <summary>File holding the API key; never the key itself. A leading <c>~/</c> means the home folder.</summary>
    public string KeyFile { get; set; } = "/run/secrets/mistral_key";

    public string Url { get; set; } = "https://api.mistral.ai/";
    public string Model { get; set; } = "mistral-large-4-0";
    public string OcrModel { get; set; } = "mistral-ocr-latest";
    public string EmbeddingModel { get; set; } = "mistral-embed";
    public int EmbeddingDimensions { get; set; } = 1024;

    /// <summary>
    /// Estimated cost of all paid requests per local day after which they stop: 2 USD in production (decision 16),
    /// 5 USD on a development day (decision 20).
    /// </summary>
    public decimal DailyLimitUsd { get; set; } = 2m;

    /// <summary>Estimated chat prices per million tokens (OmNom's estimate; compare with Mistral's billing).</summary>
    public decimal ChatInputPricePerMillionUsd { get; set; } = 0.70m;

    public decimal ChatOutputPricePerMillionUsd { get; set; } = 2.10m;

    /// <summary>Estimated embedding price per million input tokens.</summary>
    public decimal EmbeddingPricePerMillionUsd { get; set; } = 0.10m;

    /// <summary>Price of one Mistral OCR page; Mistral's list price was 4 USD per 1000 pages in December 2026.</summary>
    public decimal OcrPricePerPageUsd { get; set; } = 0.004m;
}
