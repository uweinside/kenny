using Kenny.Core;
using Kenny.Core.Access;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Research;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Research;

public sealed class AskKennyTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Followups_preserve_scope_and_safe_task_records_with_mocked_AI_only()
    {
        using var database = PostgresFixture.Instance.CreateDatabase();
        var document = Guid.NewGuid();
        var page = Guid.NewGuid();
        var retriever = new FakeRetriever(new(
        [
            new(document, page, 1, "Synthetic statement", null, "The approved amount is EUR 12.50."),
        ]));
        var chat = new FakeChat(
            $$$"""
            {"status":"answered","claims":[{"text":"The approved amount is cited.","citations":[
              {"documentId":"{{{document}}}","pageId":"{{{page}}}","pageNumber":1,"quote":"EUR 12.50"}
            ]}],"calculation":null,"insufficientReason":null}
            """);
        await using var provider = Services(database, retriever, chat);
        var service = provider.GetRequiredService<AskKenny>();
        var conversation = Guid.NewGuid();
        var workspace = new ResearchWorkspaceState
        {
            Filters = new() { Text = "approved", Limit = 25 },
            SelectedIds = [document],
        };
        var caller = new SignedInUser(7, "tester", "Tester", false, "synthetic");
        var first = await service.AskAsync(new(conversation, "What is approved?", workspace, []), caller, Ct);
        var second = await service.AskAsync(
            new(conversation, "And what currency is it?", workspace,
                [new("What is approved?", "The approved amount is cited.")]),
            caller, Ct);

        Assert.Equal(ResearchAnswerStatus.Answered, first.Status);
        Assert.Equal(ResearchAnswerStatus.Answered, second.Status);
        Assert.All(retriever.Requests, request => Assert.Same(workspace, request.Workspace));
        Assert.Equal(2, chat.Requests.Count);
        var followup = chat.Requests[1];
        Assert.Equal(["system", "user", "assistant", "user"], followup.Select(m => m.Role.ToString()));
        Assert.Contains("What is approved?", followup[1].Text, StringComparison.Ordinal);
        Assert.Contains("The approved amount is cited.", followup[2].Text, StringComparison.Ordinal);

        await using var db = database.CreateDbContext();
        var runs = await db.AiTaskRuns.OrderBy(r => r.SourcePart).ToListAsync(Ct);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal("research", run.Source);
            Assert.Equal(conversation.ToString("N"), run.SourceItemId);
            Assert.DoesNotContain("approved amount", run.Outcome + run.Name, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Empty(await db.Costs.ToListAsync(Ct));
    }

    static ServiceProvider Services(
        TestDatabase database,
        IResearchEvidenceRetriever retriever,
        IChatClient chat)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(database.Connection);
        services.AddOptions<KennyOptions>().Configure(o => o.Mistral.DailyLimitUsd = 5);
        services.AddKennyCore();
        services.AddSingleton(retriever);
        services.AddSingleton(chat);
        return services.BuildServiceProvider();
    }

    sealed class FakeRetriever(ResearchEvidenceSet evidence) : IResearchEvidenceRetriever
    {
        public List<(ResearchWorkspaceState Workspace, string Question, SignedInUser? Caller)> Requests { get; } = [];

        public Task<ResearchEvidenceSet> RetrieveAsync(
            ResearchWorkspaceState workspace,
            string question,
            SignedInUser? caller,
            CancellationToken cancellationToken)
        {
            Requests.Add((workspace, question, caller));
            return Task.FromResult(evidence);
        }
    }

    sealed class FakeChat(string content) : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, content)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata)
                ? new ChatClientMetadata("mock", null, "mock")
                : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
