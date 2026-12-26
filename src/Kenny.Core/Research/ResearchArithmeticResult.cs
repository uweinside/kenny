namespace Kenny.Core.Research;

/// <summary>A deterministic result calculated by Kenny, never copied from model output.</summary>
public sealed record ResearchArithmeticResult(
    ResearchArithmeticOperation Operation,
    decimal Value,
    string Currency,
    IReadOnlyList<ResearchArithmeticOperand> Operands);
