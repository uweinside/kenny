namespace Kenny.Core.Research;

/// <summary>A prior question and Kenny's verified, cited answer.</summary>
public sealed record ResearchTurn(string Question, string Answer)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Question);
        ArgumentException.ThrowIfNullOrWhiteSpace(Answer);
        if (Question.Length > 1000 || Answer.Length > 8000)
            throw new ArgumentException("The conversation turn is too long.");
    }
}
