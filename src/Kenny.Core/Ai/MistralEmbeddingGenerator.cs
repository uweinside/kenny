using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core.Configuration;
using Kenny.Core.Ocr;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>Generates float embeddings through Mistral without exposing request or response text.</summary>
public sealed partial class MistralEmbeddingGenerator(
    HttpClient http,
    MistralKey key,
    IOptionsMonitor<KennyOptions> settings,
    MistralTimings timings,
    ILogger<MistralEmbeddingGenerator> logger)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var input = values.ToList();
        if (input.Count == 0)
            return new GeneratedEmbeddings<Embedding<float>>();
        var model = options?.ModelId ?? settings.CurrentValue.Mistral.EmbeddingModel;
        var apiKey = await key.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (apiKey is null)
            return new EmbeddingFailureDetails(EmbeddingFailure.Unavailable, NoPaidWork: true).ToBatch();

        var dimensions = options?.Dimensions ?? settings.CurrentValue.Mistral.EmbeddingDimensions;
        var body = new JsonObject
        {
            ["model"] = model,
            ["input"] = JsonSerializer.SerializeToNode(input),
            ["output_dimension"] = dimensions,
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("v1/embeddings", UriKind.Relative))
            {
                Content = JsonContent.Create(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timings.ChatTimeout);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token)
                .ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                LogHttp(code);
                var failure = code is 401 or 402 or 403 or 404 or 408 or 429 or (>= 500 and <= 599)
                    ? EmbeddingFailure.Unavailable : EmbeddingFailure.Rejected;
                return new EmbeddingFailureDetails(failure, NoPaidWork: true).ToBatch();
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timer.Token).ConfigureAwait(false);
            var answer = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: timer.Token)
                .ConfigureAwait(false);
            return Read(answer, input.Count, model, dimensions);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unreachable("Timeout");
        }
        catch (HttpRequestException ex)
        {
            return Unreachable(ex.HttpRequestError.ToString());
        }
        catch (IOException ex)
        {
            return Unreachable(ex.GetType().Name);
        }
        catch (JsonException)
        {
            return InvalidResponse();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceType == typeof(EmbeddingGeneratorMetadata))
        {
            var mistral = settings.CurrentValue.Mistral;
            return new EmbeddingGeneratorMetadata(
                "Mistral", new Uri(mistral.Url), mistral.EmbeddingModel, mistral.EmbeddingDimensions);
        }
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() => http.Dispose();

    GeneratedEmbeddings<Embedding<float>> Read(JsonElement answer, int expected, string model, int dimensions)
    {
        if (answer.ValueKind != JsonValueKind.Object
            || !answer.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() != expected)
            return InvalidResponse();

        var sorted = new Embedding<float>[expected];
        var position = 0;
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                return InvalidResponse();
            var index = position++;
            if (row.TryGetProperty("index", out var ordinal)
                && (ordinal.ValueKind != JsonValueKind.Number || !ordinal.TryGetInt32(out index)))
                return InvalidResponse();
            if (index < 0 || index >= expected || sorted[index] is not null
                || !row.TryGetProperty("embedding", out var embedding) || embedding.ValueKind != JsonValueKind.Array
                || embedding.GetArrayLength() != dimensions)
                return InvalidResponse();

            var vector = embedding.Deserialize<float[]>();
            if (vector is null || vector.Any(value => !float.IsFinite(value)))
                return InvalidResponse();
            sorted[index] = new Embedding<float>(vector) { ModelId = model };
        }
        int? units = null;
        if (answer.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null)
        {
            if (usage.ValueKind != JsonValueKind.Object)
                return InvalidResponse();
            if (usage.TryGetProperty("total_tokens", out var total) && total.ValueKind != JsonValueKind.Null)
            {
                if (total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var count) || count < 0)
                    return InvalidResponse();
                units = count;
            }
        }
        return new GeneratedEmbeddings<Embedding<float>>(sorted)
        {
            Usage = new UsageDetails { InputTokenCount = units },
        };
    }

    GeneratedEmbeddings<Embedding<float>> InvalidResponse()
    {
        LogInvalidResponse();
        return new EmbeddingFailureDetails(EmbeddingFailure.Rejected, NoPaidWork: false).ToBatch();
    }

    GeneratedEmbeddings<Embedding<float>> Unreachable(string error)
    {
        LogUnreachable(error);
        return new EmbeddingFailureDetails(EmbeddingFailure.Unavailable, NoPaidWork: false).ToBatch();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral embeddings: HTTP {StatusCode}")]
    partial void LogHttp(int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral embeddings: no answer ({Error})")]
    partial void LogUnreachable(string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral embeddings: invalid response")]
    partial void LogInvalidResponse();
}
