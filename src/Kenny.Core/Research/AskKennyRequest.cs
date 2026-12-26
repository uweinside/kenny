namespace Kenny.Core.Research;

/// <summary>One question in a scoped conversation. Prior content remains in the browser, not the database task record.</summary>
public sealed record AskKennyRequest(
    Guid ConversationId,
    string Question,
    ResearchWorkspaceState Workspace,
    IReadOnlyList<ResearchTurn> History)
{
    public void Validate()
    {
        if (ConversationId == Guid.Empty)
            throw new ArgumentException("A conversation ID is required.", nameof(ConversationId));
        ArgumentException.ThrowIfNullOrWhiteSpace(Question);
        if (Question.Length > 1000)
            throw new ArgumentException("The question is too long.", nameof(Question));
        ArgumentNullException.ThrowIfNull(Workspace);
        ArgumentNullException.ThrowIfNull(History);
        ArgumentNullException.ThrowIfNull(Workspace.Filters);
        ArgumentNullException.ThrowIfNull(Workspace.SelectedIds);
        if (!Enum.IsDefined(Workspace.GroupBy) || Workspace.SelectedIds.Count > 5_000
            || Workspace.SelectedIds.Any(id => id == Guid.Empty))
            throw new ArgumentException("The research workspace is invalid.", nameof(Workspace));
        if (History.Count > 20)
            throw new ArgumentException("The conversation has too many turns.", nameof(History));
    }
}
