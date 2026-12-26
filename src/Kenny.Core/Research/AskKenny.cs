using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Research;

/// <summary>Answers a scoped question, verifies every page citation and computes arithmetic in Kenny.</summary>
public sealed class AskKenny(
    IResearchEvidenceRetriever evidence,
    AiTaskChat tasks,
    IOptionsMonitor<KennyOptions> options)
{
    const string TaskName = "research-cited-answer";
    const string CheckVersion = "citations-1";

    public async Task<ResearchAnswer> AskAsync(
        AskKennyRequest request,
        SignedInUser? caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        foreach (var turn in request.History)
            turn.Validate();
        if (caller is null)
            return CitedAnswerPolicy.Insufficient("The visible research scope is unavailable. Sign in and try again.");

        var task = await tasks.StartAsync(new(
            TaskName,
            new AiTaskSource(
                Source: "research",
                SourceItemId: request.ConversationId.ToString("N"),
                SourcePart: request.History.Count + 1),
            ResearchPrompt.Version,
            CheckVersion), cancellationToken).ConfigureAwait(false);
        try
        {
            var found = await evidence.RetrieveAsync(
                request.Workspace, request.Question, caller, cancellationToken).ConfigureAwait(false);
            if (found.TooLarge)
                return await CompleteAsync(task, AiTaskState.Skipped, "ScopeTooLarge",
                    CitedAnswerPolicy.Insufficient("This scope is too large to inspect safely. Select fewer documents and try again."),
                    [], cancellationToken).ConfigureAwait(false);
            if (found.Pages.Count == 0)
                return await CompleteAsync(task, AiTaskState.Skipped, "NoEvidence",
                    CitedAnswerPolicy.Insufficient("No visible page evidence matches this question and research scope."),
                    [], cancellationToken).ConfigureAwait(false);

            var messages = new List<ChatMessage> { new(ChatRole.System, ResearchPrompt.SystemMessage) };
            foreach (var turn in request.History)
            {
                messages.Add(new(ChatRole.User, turn.Question));
                messages.Add(new(ChatRole.Assistant, turn.Answer));
            }
            messages.Add(new(ChatRole.User, ResearchPrompt.UserMessage(request.Question, found.Pages)));
            var reply = await tasks.SendAsync(task, messages, new()
            {
                ModelId = options.CurrentValue.Mistral.Model,
                Temperature = (float)MistralChatClient.Temperature,
                MaxOutputTokens = 8_192,
                ResponseFormat = ChatResponseFormat.Json,
            }, cancellationToken).ConfigureAwait(false);
            if (reply.BudgetExceeded)
                return await CompleteAsync(task, AiTaskState.Skipped, "DailyLimit",
                    new(ResearchAnswerStatus.Unavailable, [], null, "The daily AI limit has been reached. Classic search is still available."),
                    [], cancellationToken).ConfigureAwait(false);
            var providerAnswer = reply.ProviderAnswer;
            var content = providerAnswer?.Content ?? reply.Response.Text;
            if (providerAnswer?.Failure is not null || string.IsNullOrWhiteSpace(content))
                return await CompleteAsync(task, AiTaskState.Failed, "ProviderUnavailable",
                    new(ResearchAnswerStatus.Unavailable, [], null, "The AI provider is unavailable. Classic search remains available."),
                    [], cancellationToken).ConfigureAwait(false);
            if (!CitedAnswerPolicy.TryValidate(content, found, out var answer, out var problem))
                return await CompleteAsync(task, AiTaskState.Failed, problem,
                    CitedAnswerPolicy.Insufficient("The AI response could not be tied safely to exact document and page evidence."),
                    [], cancellationToken).ConfigureAwait(false);

            var checks = new List<AiTaskCheck>
            {
                new() { Check = "citations", Target = "answer", Decision = "Verified" },
            };
            if (answer.Arithmetic is not null)
                checks.Add(new() { Check = "arithmetic", Target = "answer", Decision = "Computed" });
            return await CompleteAsync(task, AiTaskState.Succeeded, answer.Status.ToString(), answer, checks, cancellationToken)
                .ConfigureAwait(false);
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

    async Task<ResearchAnswer> CompleteAsync(
        AiTaskContext task,
        AiTaskState state,
        string outcome,
        ResearchAnswer answer,
        IReadOnlyList<AiTaskCheck> checks,
        CancellationToken cancellationToken)
    {
        await tasks.CompleteAsync(task, state, outcome, checks, cancellationToken).ConfigureAwait(false);
        return answer;
    }
}
