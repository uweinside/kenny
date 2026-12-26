using Kenny.Core.Ai;
using Kenny.Tests.Jobs;
using Kenny.Tests.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Kenny.Tests.Ai;

public sealed class AiTaskChatTests : IDisposable
{
    const string SyntheticPrompt = "Synthetic document task";
    readonly MistralMock _mistral = new();

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reusable_task_records_document_source_provider_and_cost_without_prompt_content()
    {
        _mistral.Chat((200, MistralMock.ChatAnswer("Synthetic answer")));
        await using var kenny = new JobHarness(null, o => o.Mistral.Url = _mistral.Url);
        await kenny.PrepareAsync();
        var documentId = Guid.NewGuid();
        var definition = new AiTaskDefinition(
            "document-classification",
            new AiTaskSource(DocumentId: documentId, Source: "import", SourceItemId: "synthetic-12", SourcePart: 3),
            2,
            "schema-1");
        var task = await kenny.Tasks.StartAsync(definition, Ct);

        var reply = await kenny.Tasks.SendAsync(
            task,
            [
                new ChatMessage(ChatRole.System, "Synthetic task rules"),
                new ChatMessage(ChatRole.Assistant, "Synthetic prior answer"),
                new ChatMessage(ChatRole.User, SyntheticPrompt),
            ],
            new ChatOptions { ModelId = "mistral-large-4-0", MaxOutputTokens = 100, ResponseFormat = ChatResponseFormat.Json },
            Ct);
        await kenny.Tasks.CompleteAsync(
            task,
            AiTaskState.Succeeded,
            "Classified",
            [new AiTaskCheck { Check = "schema", Target = "classification", Decision = "Accepted" }],
            Ct);

        Assert.False(reply.BudgetExceeded);
        var messages = _mistral.ChatRequests.Single().RootElement.GetProperty("messages");
        Assert.Equal(["system", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        await using var db = kenny.Database();
        var run = await db.AiTaskRuns.Include(r => r.Checks).SingleAsync(Ct);
        Assert.Equal(documentId, run.DocumentId);
        Assert.Equal("import", run.Source);
        Assert.Equal("synthetic-12", run.SourceItemId);
        Assert.Equal(3, run.SourcePart);
        Assert.Equal("document-classification", run.Name);
        Assert.Equal("Mistral", run.Provider);
        Assert.Equal("mistral-large-4-0", run.Model);
        Assert.Equal(2, run.PromptVersion);
        Assert.Equal("schema-1", run.CheckVersion);
        Assert.Equal("Classified", run.Outcome);
        var cost = await db.Costs.SingleAsync(Ct);
        Assert.Equal(documentId, cost.DocumentId);
        Assert.Equal(run.Id, cost.TaskRunId);
        Assert.Equal("Mistral", cost.Provider);
        Assert.False(cost.Reserved);
        var safeProvenance = run.Name + run.Source + run.SourceItemId + string.Join("", run.Checks.Select(c => c.Check + c.Target + c.Decision));
        Assert.DoesNotContain(SyntheticPrompt, safeProvenance, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic answer", safeProvenance, StringComparison.Ordinal);
    }

    public void Dispose() => _mistral.Dispose();
}
