using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>
/// Runs provider-neutral chat requests through <see cref="IChatClient"/>. A logical task owns all attempts, safe check
/// decisions and costs. This service has no OCR capability and stores no prompt or reply content.
/// </summary>
public sealed class AiTaskChat(
    IChatClient chat,
    IDbContextFactory<KennyDb> databases,
    Spending spending,
    IOptionsMonitor<KennyOptions> options,
    TimeProvider time)
{
    static readonly ChatClientMetadata Unnamed = new("local", null, "none");
    const string Mistral = "Mistral";

    /// <summary>Starts one task record before any paid request is sent.</summary>
    public async Task<AiTaskContext> StartAsync(AiTaskDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Validate();
        var metadata = Metadata();
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = new AiTaskRun
        {
            Name = definition.Name,
            JobId = definition.Source.JobId,
            DocumentId = definition.Source.DocumentId,
            Source = definition.Source.Source,
            SourceItemId = definition.Source.SourceItemId,
            SourcePart = definition.Source.SourcePart,
            Provider = metadata.ProviderName ?? Unnamed.ProviderName!,
            Model = metadata.DefaultModelId ?? Unnamed.DefaultModelId!,
            PromptVersion = definition.PromptVersion,
            CheckVersion = definition.CheckVersion,
            State = AiTaskState.Running,
            Started = time.GetUtcNow(),
        };
        db.AiTaskRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new AiTaskContext(run.Id, definition);
    }

    /// <summary>Sends one attempt with an atomic shared-budget reservation and records usage for the task.</summary>
    public async Task<AiChatReply> SendAsync(
        AiTaskContext task,
        IEnumerable<ChatMessage> messages,
        ChatOptions chatOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(chatOptions);
        var input = messages.ToList();
        var metadata = Metadata();
        var provider = metadata.ProviderName ?? Unnamed.ProviderName!;
        var model = chatOptions.ModelId ?? metadata.DefaultModelId ?? Unnamed.DefaultModelId!;
        var estimate = Estimate(provider, input, chatOptions.MaxOutputTokens ?? 0);
        SpendingReservation? reservation = null;
        if (estimate > 0)
        {
            reservation = await spending.ReserveAsync(
                task.Definition.Source,
                task.RunId,
                provider,
                model,
                CostKind.Chat,
                EstimatedUnits(input, chatOptions.MaxOutputTokens ?? 0),
                estimate,
                cancellationToken).ConfigureAwait(false);
            if (reservation is null)
                return new AiChatReply(new ChatResponse(), null, true, 0);
        }

        try
        {
            var response = await chat.GetResponseAsync(input, chatOptions, cancellationToken).ConfigureAwait(false);
            var answer = response.RawRepresentation as ChatAnswer;
            var promptTokens = (int)(response.Usage?.InputTokenCount ?? answer?.Usage.PromptTokens ?? 0);
            var completionTokens = (int)(response.Usage?.OutputTokenCount ?? answer?.Usage.CompletionTokens ?? 0);
            var cost = Price(provider, promptTokens, completionTokens);
            var outcomeUnknown = answer?.Failure is ChatFailure.Unreachable or ChatFailure.InvalidResponse;
            if (reservation is not null && (promptTokens + completionTokens > 0 || !outcomeUnknown))
                await spending.SettleAsync(reservation, promptTokens + completionTokens, cost, cancellationToken).ConfigureAwait(false);
            task.Requests++;
            task.PromptTokens += promptTokens;
            task.CompletionTokens += completionTokens;
            task.MicroUsd += (long)Math.Ceiling(cost * 1_000_000m);
            return new AiChatReply(response, answer, false, cost);
        }
        catch
        {
            // The provider may have accepted the request, so an unexpected failure keeps the reservation as a conservative
            // charge rather than reopening the budget for work that might have cost money.
            throw;
        }
    }

    /// <summary>Completes the logical task and stores only non-content check decisions.</summary>
    public async Task CompleteAsync(
        AiTaskContext task,
        AiTaskState state,
        string outcome,
        IReadOnlyList<AiTaskCheck> checks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        ArgumentNullException.ThrowIfNull(checks);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await db.AiTaskRuns.SingleAsync(r => r.Id == task.RunId, cancellationToken).ConfigureAwait(false);
        run.State = state;
        run.Outcome = outcome;
        run.Requests = task.Requests;
        run.PromptTokens = task.PromptTokens;
        run.CompletionTokens = task.CompletionTokens;
        run.MicroUsd = await db.Costs.Where(c => c.TaskRunId == task.RunId).SumAsync(c => c.MicroUsd, cancellationToken).ConfigureAwait(false);
        run.Completed = time.GetUtcNow();
        foreach (var check in checks)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(check.Check);
            ArgumentException.ThrowIfNullOrWhiteSpace(check.Target);
            ArgumentException.ThrowIfNullOrWhiteSpace(check.Decision);
            if (check.Check.Length > 64 || check.Target.Length > 256 || check.Decision.Length > 64 || check.Reason?.Length > 64)
                throw new ArgumentException("An AI check decision is too long.", nameof(checks));
            run.Checks.Add(new AiTaskCheck
            {
                Check = check.Check,
                Target = check.Target,
                Decision = check.Decision,
                Reason = check.Reason,
            });
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    ChatClientMetadata Metadata() => chat.GetService<ChatClientMetadata>() ?? Unnamed;

    decimal Estimate(string provider, IReadOnlyList<ChatMessage> messages, int maxOutputTokens) =>
        provider == Mistral
            ? Price(provider, messages.Sum(m => m.Text.Length) / 3, maxOutputTokens)
            : 0;

    static int EstimatedUnits(IReadOnlyList<ChatMessage> messages, int maxOutputTokens) =>
        messages.Sum(m => m.Text.Length) / 3 + maxOutputTokens;

    decimal Price(string provider, int promptTokens, int completionTokens) =>
        provider == Mistral
            ? (promptTokens * options.CurrentValue.Mistral.ChatInputPricePerMillionUsd
                + completionTokens * options.CurrentValue.Mistral.ChatOutputPricePerMillionUsd) / 1_000_000m
            : 0;
}
