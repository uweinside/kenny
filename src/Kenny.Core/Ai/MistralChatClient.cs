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

/// <summary>
/// One request to Mistral's chat completions with OmNom's settings (docs/design.md, "Request"). Retries belong to the caller,
/// because OmNom counts format errors and HTTP errors in one loop. Logs tokens and status codes, never text or reasoning.
/// </summary>
public sealed partial class MistralChatClient(
    HttpClient http,
    MistralKey key,
    IOptionsMonitor<KennyOptions> settings,
    MistralTimings timings,
    ILogger<MistralChatClient> logger)
    : IChatClient
{
    public const double Temperature = 0;
    public const string ReasoningEffort = "high";
    public const string ResponseFormat = "json_object";
    const int DefaultTokenLimit = 32_768;

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var input = messages.ToList();
        if (options?.Instructions is { Length: > 0 } instructions && !input.Any(m => m.Role == ChatRole.System))
            input.Insert(0, new ChatMessage(ChatRole.System, instructions));
        var maxTokens = options?.MaxOutputTokens ?? DefaultTokenLimit;
        var model = options?.ModelId ?? settings.CurrentValue.Mistral.Model;
        var temperature = options?.Temperature ?? (float)Temperature;
        var json = options?.ResponseFormat is ChatResponseFormatJson;
        var answer = await SendCoreAsync(input, maxTokens, model, temperature, json, cancellationToken).ConfigureAwait(false);
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, answer.Content ?? ""))
        {
            ModelId = model,
            FinishReason = answer.FinishReason is { Length: > 0 } finish ? new ChatFinishReason(finish) : null,
            RawRepresentation = answer,
            Usage = new UsageDetails
            {
                InputTokenCount = answer.Usage.PromptTokens,
                OutputTokenCount = answer.Usage.CompletionTokens,
                TotalTokenCount = answer.Usage.PromptTokens + answer.Usage.CompletionTokens,
            },
        };
        return response;
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Mistral chat is requested as a complete task response.");

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceType == typeof(ChatClientMetadata))
            return new ChatClientMetadata("Mistral", new Uri(settings.CurrentValue.Mistral.Url), settings.CurrentValue.Mistral.Model);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() => http.Dispose();

    async Task<ChatAnswer> SendCoreAsync(
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        string model,
        float? temperature,
        bool jsonResponse,
        CancellationToken cancellationToken)
    {
        var apiKey = await key.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (apiKey is null)
            return new ChatAnswer(null, ChatUsage.None, null, ChatFailure.NoKey, 0);

        var body = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = temperature ?? Temperature,
            ["max_tokens"] = maxTokens,
            ["reasoning_effort"] = ReasoningEffort,
            ["messages"] = new JsonArray(messages.Select(message => new JsonObject
            {
                ["role"] = message.Role == ChatRole.System ? "system" : message.Role == ChatRole.Assistant ? "assistant" : "user",
                ["content"] = message.Text,
            }).ToArray<JsonNode>()),
        };
        if (jsonResponse)
            body["response_format"] = new JsonObject { ["type"] = ResponseFormat };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("v1/chat/completions", UriKind.Relative)) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timings.ChatTimeout);
            using var response = await http.SendAsync(request, timer.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                LogHttp(code);
                return new ChatAnswer(null, ChatUsage.None, null, ChatFailure.Http, code);
            }
            var answer = await response.Content.ReadFromJsonAsync<JsonObject>(timer.Token).ConfigureAwait(false);
            return Read(answer, code);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnreachable("Timeout");
            return new ChatAnswer(null, ChatUsage.None, null, ChatFailure.Unreachable, 0);
        }
        catch (HttpRequestException ex)
        {
            LogUnreachable(ex.HttpRequestError.ToString());
            return new ChatAnswer(null, ChatUsage.None, null, ChatFailure.Unreachable, 0);
        }
        catch (JsonException)
        {
            return new ChatAnswer(null, ChatUsage.None, null, ChatFailure.InvalidResponse, 200);
        }
    }

    ChatAnswer Read(JsonObject? answer, int code)
    {
        var usage = answer?["usage"] as JsonObject;
        var tokens = new ChatUsage(
            Int(usage?["prompt_tokens"]),
            Int(usage?["completion_tokens"]),
            Int((usage?["completion_tokens_details"] as JsonObject)?["reasoning_tokens"]));
        var choice = (answer?["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var finish = choice?["finish_reason"]?.GetValueKind() == JsonValueKind.String ? (string?)choice["finish_reason"] : null;
        var content = (choice?["message"] as JsonObject)?["content"];
        LogAnswer(code, finish ?? "?", tokens.PromptTokens, tokens.CompletionTokens, tokens.ReasoningTokens);
        if (choice is null)
            return new ChatAnswer(null, tokens, finish, ChatFailure.InvalidResponse, code);
        if (finish == "length")
            return new ChatAnswer(null, tokens, finish, null, code);
        var text = Clean(Text(content));
        return text.Length == 0
            ? new ChatAnswer(null, tokens, finish, ChatFailure.NoText, code)
            : new ChatAnswer(text, tokens, finish, null, code);
    }

    // Content is a string, or a list of blocks of which only "text" counts; "thinking" blocks are reasoning.
    static string Text(JsonNode? content) => content switch
    {
        JsonValue value when value.GetValueKind() == JsonValueKind.String => (string?)value ?? "",
        JsonArray blocks => string.Concat(blocks.OfType<JsonObject>()
            .Where(b => (string?)b["type"] == "text" && b["text"]?.GetValueKind() == JsonValueKind.String)
            .Select(b => (string?)b["text"])),
        _ => "",
    };

    /// <summary>OmNom's clean-up: a leading <c>&lt;think&gt;…&lt;/think&gt;</c> and a surrounding code fence are removed.</summary>
    public static string Clean(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        content = content.Trim();
        if (content.StartsWith("<think>", StringComparison.Ordinal) && content.Contains("</think>", StringComparison.Ordinal))
            content = content[(content.IndexOf("</think>", StringComparison.Ordinal) + "</think>".Length)..].Trim();
        if (content.Length >= 6 && content.StartsWith("```", StringComparison.Ordinal) && content.EndsWith("```", StringComparison.Ordinal))
        {
            content = content[3..^3];
            if (content.StartsWith("json", StringComparison.Ordinal))
                content = content[4..];
            content = content.Trim();
        }
        return content;
    }

    static int Int(JsonNode? node) => node?.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<int>(out var n) ? n : 0;

    [LoggerMessage(Level = LogLevel.Information, Message = "Mistral chat: HTTP {StatusCode}, finish {FinishReason}, {PromptTokens} prompt and {CompletionTokens} completion tokens ({ReasoningTokens} reasoning)")]
    partial void LogAnswer(int statusCode, string finishReason, int promptTokens, int completionTokens, int reasoningTokens);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral chat: HTTP {StatusCode}")]
    partial void LogHttp(int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mistral chat: no answer ({Error})")]
    partial void LogUnreachable(string error);
}
