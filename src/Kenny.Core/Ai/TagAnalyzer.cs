using System.Text.Json;
using Kenny.Core.Configuration;
using Kenny.Core.Ocr;
using Kenny.Core.Tags;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>
/// Asks the provider for one yes/no/unsure verdict per non-manual tag candidate. Content stays in <c>ai-tags-reply.json</c>;
/// the task record keeps only candidate names, safe verdicts and reason codes.
/// </summary>
public sealed partial class TagAnalyzer(
    AiTaskChat tasks,
    TagStore tags,
    IOptionsMonitor<KennyOptions> options,
    MistralTimings timings,
    Random random,
    TimeProvider time,
    ILogger<TagAnalyzer> logger)
{
    public const int TokenLimit = 32_768;
    public const int LargerTokenLimit = 65_536;
    public const int TrialTokenLimit = 2_048;
    public const int LargerTrialTokenLimit = 4_096;
    const int Attempts = 3;
    const string TaskName = "tag-proposal";
    const string TrialTaskName = "tag-rule-trial";
    const string CheckVersion = "signals-1";

    public async Task<TagAnalysisResult> AnalyseAsync(
        string jobId,
        string ocrText,
        ModelReply proposal,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(ocrText);
        ArgumentNullException.ThrowIfNull(proposal);
        var candidates = TaggingPrompt.Candidates(await tags.CatalogForJobAsync(jobId, cancellationToken).ConfigureAwait(false));
        return await AnalyseAsync(
            AiTaskSource.ForJob(jobId), TaskName, candidates, ocrText, proposal,
            TokenLimit, LargerTokenLimit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tries one unsaved definition against one visible document without changing the tag catalog.</summary>
    public Task<TagAnalysisResult> AnalyseTrialAsync(
        AiTaskSource source,
        TagDefinition definition,
        string ocrText,
        ModelReply proposal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(definition);
        return AnalyseAsync(
            source, TrialTaskName, [definition with { Mode = TagMode.Prefill }], ocrText, proposal,
            TrialTokenLimit, LargerTrialTokenLimit, cancellationToken);
    }

    async Task<TagAnalysisResult> AnalyseAsync(
        AiTaskSource source,
        string taskName,
        IReadOnlyList<TagDefinition> candidates,
        string ocrText,
        ModelReply proposal,
        int initialTokenLimit,
        int largerTokenLimit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ocrText);
        ArgumentNullException.ThrowIfNull(proposal);
        var task = await tasks.StartAsync(
            new AiTaskDefinition(taskName, source, TaggingPrompt.Version, CheckVersion),
            cancellationToken).ConfigureAwait(false);
        var sourceId = source.JobId ?? source.DocumentId?.ToString("N") ?? source.SourceItemId ?? "tag-trial";
        if (candidates.Count == 0)
        {
            await tasks.CompleteAsync(task, AiTaskState.Skipped, "NoCandidates", [], cancellationToken).ConfigureAwait(false);
            return new("""{"tags":[]}""", null, ChatUsage.None, 0, 0);
        }

        var user = TaggingPrompt.User(proposal, ocrText);
        var usage = ChatUsage.None;
        var cost = 0m;
        var requests = 0;
        var limit = initialTokenLimit;
        string? formatError = null;
        AnalysisProblem problem = AnalysisProblem.Unreachable;
        try
        {
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                var reply = await tasks.SendAsync(task,
                    [
                        new ChatMessage(ChatRole.System, TaggingPrompt.System(candidates, formatError)),
                        new ChatMessage(ChatRole.User, user),
                    ],
                    new ChatOptions
                    {
                        ModelId = options.CurrentValue.Mistral.Model,
                        Temperature = (float)MistralChatClient.Temperature,
                        MaxOutputTokens = limit,
                        ResponseFormat = ChatResponseFormat.Json,
                    }, cancellationToken).ConfigureAwait(false);
                if (reply.BudgetExceeded)
                {
                    await tasks.CompleteAsync(task, AiTaskState.Skipped, AnalysisProblem.DailyLimit.ToString(), [], cancellationToken)
                        .ConfigureAwait(false);
                    return new(null, AnalysisProblem.DailyLimit, usage, cost, requests);
                }
                var answer = reply.ProviderAnswer ?? FromResponse(reply.Response);
                if (answer.Failure == ChatFailure.NoKey)
                {
                    await tasks.CompleteAsync(task, AiTaskState.Skipped, AnalysisProblem.NoKey.ToString(), [], cancellationToken)
                        .ConfigureAwait(false);
                    return new(null, AnalysisProblem.NoKey, usage, cost, requests);
                }
                requests++;
                usage = usage.Add(answer.Usage);
                cost += reply.CostUsd;
                if (answer.FinishReason == "length")
                {
                    LogTokenLimit(sourceId, limit);
                    if (limit == largerTokenLimit)
                    {
                        await tasks.CompleteAsync(task, AiTaskState.Failed, AnalysisProblem.TokenLimit.ToString(), [], cancellationToken)
                            .ConfigureAwait(false);
                        return new(null, AnalysisProblem.TokenLimit, usage, cost, requests);
                    }
                    limit = largerTokenLimit;
                    attempt--;
                    continue;
                }
                if (answer.Failure is null && answer.Content is { } content)
                {
                    var parsed = TaggingReply.Parse(content, candidates, ocrText);
                    formatError = parsed.Error;
                    if (parsed.Reply is { } valid)
                    {
                        await tasks.CompleteAsync(task, AiTaskState.Succeeded, "Succeeded", Checks(valid), cancellationToken)
                            .ConfigureAwait(false);
                        LogAnalysed(sourceId, requests, usage.PromptTokens, usage.CompletionTokens, cost);
                        return new(content, null, usage, cost, requests);
                    }
                    LogFormatError(sourceId, attempt);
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
                    await Task.Delay(timings.ChatRetryStep * attempt + TimeSpan.FromSeconds(random.NextDouble()), time, cancellationToken)
                        .ConfigureAwait(false);
            }
            await tasks.CompleteAsync(task, AiTaskState.Failed, problem.ToString(), [], cancellationToken).ConfigureAwait(false);
            LogFailed(sourceId, problem, requests);
            return new(null, problem, usage, cost, requests);
        }
        catch (OperationCanceledException)
        {
            await tasks.CompleteAsync(task, AiTaskState.Cancelled, "Cancelled", [], CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await tasks.CompleteAsync(task, AiTaskState.Failed, "ProviderError", [], CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    async Task<TagAnalysisResult> FailedAsync(
        AiTaskContext task,
        AnalysisProblem problem,
        ChatUsage usage,
        decimal cost,
        int requests,
        CancellationToken cancellationToken)
    {
        await tasks.CompleteAsync(task, AiTaskState.Failed, problem.ToString(), [], cancellationToken).ConfigureAwait(false);
        return new(null, problem, usage, cost, requests);
    }

    static IReadOnlyList<AiTaskCheck> Checks(TaggingReply reply) =>
        [new() { Check = "schema", Target = "tags", Decision = "Accepted" }, .. reply.Verdicts.Select(verdict =>
            new AiTaskCheck
            {
                Check = "tag-verdict",
                Target = verdict.Candidate,
                Decision = verdict.Kind.ToString(),
                Reason = verdict.Quote.Length == 0 ? "NoPassage" : "Passage",
            })];

    static ChatAnswer FromResponse(ChatResponse response)
    {
        var finish = response.FinishReason?.ToString();
        var usage = new ChatUsage((int)(response.Usage?.InputTokenCount ?? 0), (int)(response.Usage?.OutputTokenCount ?? 0), 0);
        return string.IsNullOrWhiteSpace(response.Text)
            ? new ChatAnswer(null, usage, finish, ChatFailure.NoText, 0)
            : new ChatAnswer(response.Text, usage, finish, null, 0);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: tag proposal after {Requests} requests, {PromptTokens} prompt and {CompletionTokens} completion tokens, estimated {CostUsd} USD")]
    partial void LogAnalysed(string jobId, int requests, int promptTokens, int completionTokens, decimal costUsd);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: tag reply cut off at the token limit of {Limit}")]
    partial void LogTokenLimit(string jobId, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: attempt {Attempt} broke the tag JSON schema")]
    partial void LogFormatError(string jobId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: no tag proposal ({Problem}) after {Requests} requests")]
    partial void LogFailed(string jobId, AnalysisProblem problem, int requests);
}
