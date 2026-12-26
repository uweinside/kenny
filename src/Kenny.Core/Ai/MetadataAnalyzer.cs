using System.Text.Json;
using Kenny.Core.Configuration;
using Kenny.Core.Maintenance;
using Kenny.Core.Ocr;
using Kenny.Core.Rules;
using Kenny.Core.Tags;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>
/// Asks the configured chat provider for a metadata proposal. OCR is an input, never a chat capability. Format and HTTP
/// retry behaviour remains OmNom-compatible; the task runner shares budget reservations and safe provenance.
/// </summary>
public sealed partial class MetadataAnalyzer(
    AiTaskChat tasks,
    CorrectionReuseService corrections,
    ArchiveContextProvider contexts,
    TagStore tagStore,
    IOptionsMonitor<KennyOptions> options,
    MistralTimings timings,
    Random random,
    TimeProvider time,
    ILogger<MetadataAnalyzer> logger)
{
    public const int TokenLimit = 32_768;
    public const int LargerTokenLimit = 65_536;
    const int Attempts = 3;
    const string TaskName = "metadata-proposal";
    const string CheckVersion = "review-1";

    public Task<AnalysisResult> AnalyseAsync(string jobId, string ocrText, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        return AnalyseAsync(
            AiTaskSource.ForJob(jobId),
            jobId,
            ocrText,
            token => corrections.GetForJobAsync(jobId, ocrText, token),
            cancellationToken);
    }

    /// <summary>Runs a source-attributed proposal for an archive import owned by an enabled Kenny account.</summary>
    public Task<AnalysisResult> AnalyseAsync(
        AiTaskSource source, int ownerId, string sourceLabel, string ocrText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLabel);
        return AnalyseAsync(
            source,
            sourceLabel,
            ocrText,
            token => corrections.GetForOwnerAsync(ownerId, ocrText, token),
            cancellationToken);
    }

    async Task<AnalysisResult> AnalyseAsync(
        AiTaskSource source,
        string logId,
        string ocrText,
        Func<CancellationToken, Task<CorrectionProposalSupport>> supportAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ocrText);
        var task = await tasks.StartAsync(
            new AiTaskDefinition(TaskName, source, MetadataPrompt.Version, CheckVersion),
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ocrText))
        {
            await CompleteAsync(task, AiTaskState.Skipped, AnalysisProblem.NoText, [], cancellationToken).ConfigureAwait(false);
            return new AnalysisResult(null, AnalysisProblem.NoText, ChatUsage.None, 0, 0);
        }
        var context = contexts.Get();
        if (context is null)
        {
            await CompleteAsync(task, AiTaskState.Skipped, AnalysisProblem.NoContext, [], cancellationToken).ConfigureAwait(false);
            return new AnalysisResult(null, AnalysisProblem.NoContext, ChatUsage.None, 0, 0);
        }

        var user = MetadataPrompt.User(ocrText);
        var usage = ChatUsage.None;
        var cost = 0m;
        var requests = 0;
        var limit = TokenLimit;
        string? formatError = null;
        AnalysisProblem problem = AnalysisProblem.Unreachable;
        try
        {
            var support = await supportAsync(cancellationToken).ConfigureAwait(false);
            var tags = await tagStore.CatalogAsync(cancellationToken).ConfigureAwait(false);
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                var system = MetadataPrompt.System(context, tags, ocrText, formatError, support);
                var reply = await tasks.SendAsync(
                    task,
                    [
                        new ChatMessage(ChatRole.System, system),
                        new ChatMessage(ChatRole.User, user),
                    ],
                    new ChatOptions
                    {
                        ModelId = options.CurrentValue.Mistral.Model,
                        Temperature = (float)MistralChatClient.Temperature,
                        MaxOutputTokens = limit,
                        ResponseFormat = ChatResponseFormat.Json,
                    },
                    cancellationToken).ConfigureAwait(false);
                if (reply.BudgetExceeded)
                {
                    await CompleteAsync(task, AiTaskState.Skipped, AnalysisProblem.DailyLimit, [], cancellationToken).ConfigureAwait(false);
                    return new AnalysisResult(null, AnalysisProblem.DailyLimit, usage, cost, requests);
                }

                var answer = reply.ProviderAnswer ?? FromResponse(reply.Response);
                if (answer.Failure == ChatFailure.NoKey)
                {
                    await CompleteAsync(task, AiTaskState.Skipped, AnalysisProblem.NoKey, [], cancellationToken).ConfigureAwait(false);
                    return new AnalysisResult(null, AnalysisProblem.NoKey, usage, cost, requests);
                }
                requests++;
                usage = usage.Add(answer.Usage);
                cost += reply.CostUsd;

                if (answer.FinishReason == "length")
                {
                    LogTokenLimit(logId, limit);
                    if (limit == LargerTokenLimit)
                    {
                        await CompleteAsync(task, AiTaskState.Failed, AnalysisProblem.TokenLimit, [], cancellationToken).ConfigureAwait(false);
                        return new AnalysisResult(null, AnalysisProblem.TokenLimit, usage, cost, requests);
                    }
                    limit = LargerTokenLimit;
                    attempt--;
                    continue;
                }

                if (answer.Failure is null && answer.Content is { } content)
                {
                    formatError = Validate(content, out var json);
                    if (formatError is null)
                    {
                        var checks = Provenance(Reviewer.Review(ModelReply.Parse(json!), ocrText, context, tags), support);
                        await CompleteAsync(task, AiTaskState.Succeeded, (AnalysisProblem?)null, checks, cancellationToken).ConfigureAwait(false);
                        LogAnalysed(logId, requests, usage.PromptTokens, usage.CompletionTokens, cost);
                        return new AnalysisResult(json, null, usage, cost, requests);
                    }
                    LogFormatError(logId, attempt);
                    problem = AnalysisProblem.InvalidReply;
                }
                else if (answer.Failure == ChatFailure.NoText)
                {
                    formatError = "Kein Antworttext";
                    problem = AnalysisProblem.InvalidReply;
                }
                else if (answer.Failure == ChatFailure.Http)
                {
                    switch (answer.StatusCode)
                    {
                        case 401 or 403:
                            return await FailedAsync(task, AnalysisProblem.Unauthorized, usage, cost, requests, cancellationToken).ConfigureAwait(false);
                        case 402:
                            return await FailedAsync(task, AnalysisProblem.PaymentRequired, usage, cost, requests, cancellationToken).ConfigureAwait(false);
                        case 404:
                            return await FailedAsync(task, AnalysisProblem.ModelNotFound, usage, cost, requests, cancellationToken).ConfigureAwait(false);
                        case 429:
                            problem = AnalysisProblem.RateLimited;
                            break;
                        case 408 or 500 or 502 or 503 or 504:
                            problem = AnalysisProblem.ServerError;
                            break;
                        default:
                            return await FailedAsync(task, AnalysisProblem.Refused, usage, cost, requests, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    problem = answer.Failure == ChatFailure.InvalidResponse ? AnalysisProblem.InvalidReply : AnalysisProblem.Unreachable;
                }

                if (attempt < Attempts)
                    await Task.Delay(timings.ChatRetryStep * attempt + TimeSpan.FromSeconds(random.NextDouble()), time, cancellationToken).ConfigureAwait(false);
            }
            await CompleteAsync(task, AiTaskState.Failed, problem, [], cancellationToken).ConfigureAwait(false);
            LogFailed(logId, problem, requests);
            return new AnalysisResult(null, problem, usage, cost, requests);
        }
        catch (OperationCanceledException)
        {
            await CompleteAsync(task, AiTaskState.Cancelled, "Cancelled", [], CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await CompleteAsync(task, AiTaskState.Failed, "ProviderError", [], CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    async Task<AnalysisResult> FailedAsync(
        AiTaskContext task,
        AnalysisProblem problem,
        ChatUsage usage,
        decimal cost,
        int requests,
        CancellationToken cancellationToken)
    {
        await CompleteAsync(task, AiTaskState.Failed, problem, [], cancellationToken).ConfigureAwait(false);
        return new AnalysisResult(null, problem, usage, cost, requests);
    }

    Task CompleteAsync(
        AiTaskContext task,
        AiTaskState state,
        AnalysisProblem? outcome,
        IReadOnlyList<AiTaskCheck> checks,
        CancellationToken cancellationToken) =>
        tasks.CompleteAsync(task, state, outcome?.ToString() ?? "Succeeded", checks, cancellationToken);

    Task CompleteAsync(
        AiTaskContext task,
        AiTaskState state,
        string outcome,
        IReadOnlyList<AiTaskCheck> checks,
        CancellationToken cancellationToken) =>
        tasks.CompleteAsync(task, state, outcome, checks, cancellationToken);

    static ChatAnswer FromResponse(ChatResponse response)
    {
        var finish = response.FinishReason?.ToString();
        var usage = new ChatUsage(
            (int)(response.Usage?.InputTokenCount ?? 0),
            (int)(response.Usage?.OutputTokenCount ?? 0),
            0);
        return string.IsNullOrWhiteSpace(response.Text)
            ? new ChatAnswer(null, usage, finish, ChatFailure.NoText, 0)
            : new ChatAnswer(response.Text, usage, finish, null, 0);
    }

    static List<AiTaskCheck> Provenance(ReviewResult review, CorrectionProposalSupport support)
    {
        var decisions = new List<AiTaskCheck>
        {
            new() { Check = "schema", Target = "reply", Decision = "Accepted" },
            new() { Check = "review", Target = "status", Decision = review.Status.ToString() },
        };
        decisions.AddRange(review.Checks.Select(check => new AiTaskCheck
        {
            Check = "review-value",
            Target = check.Label.Key,
            Decision = check.Grade.ToString(),
            Reason = check.Reason?.ToString(),
        }));
        decisions.Add(new AiTaskCheck
        {
            Check = "correction-support",
            Target = "examples",
            Decision = support.Examples.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        decisions.Add(new AiTaskCheck
        {
            Check = "correction-support",
            Target = "rules",
            Decision = support.Rules.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        return decisions;
    }

    /// <summary>
    /// OmNom's schema check: a JSON object; <c>titel</c> and <c>kurz</c> non-empty strings; <c>tags</c> and <c>felder</c> arrays of
    /// objects; <c>entscheidung</c> a string (a key of the single pass). Returns OmNom's German error text, or null when valid.
    /// </summary>
    public static string? Validate(string content, out string? json)
    {
        json = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            return "JSON ungültig bei Zeichen " + (ex.BytePositionInLine ?? 0);
        }
        using (document)
        {
            var reply = document.RootElement;
            if (reply.ValueKind != JsonValueKind.Object)
                return "JSON-Objekt erwartet";
            var issues = new List<string>();
            foreach (var key in new[] { "titel", "kurz", "felder", "tags" })
            {
                if (!reply.TryGetProperty(key, out var value))
                    issues.Add(key + " fehlt");
                else if (key is "titel" or "kurz")
                {
                    if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                        issues.Add(key + " kein nutzbarer Text");
                }
                else if (value.ValueKind != JsonValueKind.Array)
                    issues.Add(key + " kein Array");
                else if (value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.Object))
                    issues.Add(key + " enthält Nicht-Objekt");
            }
            if (issues.Count > 0)
                return string.Join(", ", issues);
            if (!reply.TryGetProperty("entscheidung", out var decision) || decision.ValueKind != JsonValueKind.String)
                return "entscheidung fehlt oder ist kein Text";
            json = reply.GetRawText();
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: metadata proposal after {Requests} requests, {PromptTokens} prompt and {CompletionTokens} completion tokens, estimated {CostUsd} USD")]
    partial void LogAnalysed(string jobId, int requests, int promptTokens, int completionTokens, decimal costUsd);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: reply cut off at the token limit of {Limit}")]
    partial void LogTokenLimit(string jobId, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: attempt {Attempt} broke the JSON schema")]
    partial void LogFormatError(string jobId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: no metadata proposal ({Problem}) after {Requests} requests")]
    partial void LogFailed(string jobId, AnalysisProblem problem, int requests);
}
