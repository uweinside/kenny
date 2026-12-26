using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kenny.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ocr;

/// <summary>
/// Mistral OCR (<c>POST /v1/ocr</c>) for a whole PDF. Retries rate limits, server errors and timeouts;
/// every other failure comes back as a <see cref="MistralOcrProblem"/>. Logs counts and status codes, never text.
/// </summary>
public sealed partial class MistralOcrClient(
    HttpClient http,
    MistralKey key,
    IOptionsMonitor<KennyOptions> options,
    MistralTimings timings,
    Random random,
    TimeProvider time,
    ILogger<MistralOcrClient> logger)
{
    public async Task<MistralOcrResult> ReadAsync(byte[] pdf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        LogRequested(pdf.Length);
        var apiKey = await key.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (apiKey is null)
            return new MistralOcrResult(null, 0, MistralOcrProblem.NoKey, 0);

        var body = new OcrRequest(options.CurrentValue.Mistral.OcrModel, new OcrDocument("document_url", "data:application/pdf;base64," + Convert.ToBase64String(pdf)), false);
        var result = new MistralOcrResult(null, 0, MistralOcrProblem.Unreachable, 0);
        for (var attempt = 1; attempt <= timings.Attempts; attempt++)
        {
            TimeSpan? retryAfter = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("v1/ocr", UriKind.Relative)) { Content = JsonContent.Create(body) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timer.CancelAfter(timings.RequestTimeout);
                using var response = await http.SendAsync(request, timer.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                LogAnswer(attempt, code);
                if (response.IsSuccessStatusCode)
                    return await ReadAnswerAsync(response, timer.Token).ConfigureAwait(false);
                result = new MistralOcrResult(null, 0, Problem(response.StatusCode), code);
                if (!Retryable(response.StatusCode))
                    return result;
                retryAfter = response.Headers.RetryAfter?.Delta;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                LogUnreachable(attempt, "Timeout");
                result = new MistralOcrResult(null, 0, MistralOcrProblem.Unreachable, 0);
            }
            catch (HttpRequestException ex)
            {
                LogUnreachable(attempt, ex.HttpRequestError.ToString());
                result = new MistralOcrResult(null, 0, MistralOcrProblem.Unreachable, 0);
            }
            if (attempt < timings.Attempts)
                await Task.Delay(Delay(attempt, retryAfter), time, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    async Task<MistralOcrResult> ReadAnswerAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var code = (int)response.StatusCode;
        OcrResponse? answer;
        try
        {
            answer = await response.Content.ReadFromJsonAsync<OcrResponse>(cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return new MistralOcrResult(null, 0, MistralOcrProblem.InvalidResponse, code);
        }
        if (answer?.Pages is not { } pages)
            return new MistralOcrResult(null, 0, MistralOcrProblem.InvalidResponse, code);
        var pageTexts = pages
            .OrderBy(p => p.Index)
            .Select(p => new OcrPageText(p.Index + 1, p.Markdown?.Trim() ?? ""))
            .ToList();
        if (pageTexts.Select(p => p.Number).Distinct().Count() != pageTexts.Count
            || pageTexts.Where((page, index) => page.Number != index + 1).Any())
            return new MistralOcrResult(null, 0, MistralOcrProblem.InvalidResponse, code);
        var text = string.Join("\n\n", pageTexts.Select(p => p.Text)).Trim();
        var charged = answer.Usage?.PagesProcessed ?? pages.Count;
        LogRead(charged, text.Length);
        return text.Length == 0
            ? new MistralOcrResult(null, charged, MistralOcrProblem.EmptyText, code, pageTexts)
            : new MistralOcrResult(text, charged, null, code, pageTexts);
    }

    TimeSpan Delay(int attempt, TimeSpan? retryAfter)
    {
        if (retryAfter is { } wait && wait > TimeSpan.Zero)
            return wait < timings.MaxRetryAfter ? wait : timings.MaxRetryAfter;
        var delay = timings.RetryDelay * Math.Pow(2, attempt - 1);
        return delay + (timings.RetryDelay / 2 * random.NextDouble());
    }

    static bool Retryable(HttpStatusCode status) => status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    static MistralOcrProblem Problem(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => MistralOcrProblem.Unauthorized,
        HttpStatusCode.PaymentRequired => MistralOcrProblem.PaymentRequired,
        HttpStatusCode.TooManyRequests => MistralOcrProblem.RateLimited,
        >= HttpStatusCode.InternalServerError => MistralOcrProblem.ServerError,
        _ => MistralOcrProblem.InvalidResponse,
    };

    sealed record OcrRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("document")] OcrDocument Document,
        [property: JsonPropertyName("include_image_base64")] bool IncludeImages);

    sealed record OcrDocument(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("document_url")] string DocumentUrl);

    sealed record OcrResponse(
        [property: JsonPropertyName("pages")] IReadOnlyList<OcrPage>? Pages,
        [property: JsonPropertyName("usage_info")] OcrUsage? Usage);

    sealed record OcrPage(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("markdown")] string? Markdown);

    sealed record OcrUsage([property: JsonPropertyName("pages_processed")] int? PagesProcessed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mistral OCR attempt {Attempt}: HTTP {StatusCode}")]
    partial void LogAnswer(int attempt, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral OCR attempt {Attempt}: no answer ({Error})")]
    partial void LogUnreachable(int attempt, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mistral OCR read {Pages} pages, {Characters} characters")]
    partial void LogRead(int pages, int characters);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Mistral OCR requested: PDF size {PdfBytes} bytes")]
    partial void LogRequested(int pdfBytes);
}
