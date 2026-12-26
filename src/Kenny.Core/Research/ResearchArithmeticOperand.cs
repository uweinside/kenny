namespace Kenny.Core.Research;

/// <summary>An exact amount parsed locally from a cited literal.</summary>
public sealed record ResearchArithmeticOperand(string Literal, decimal Value, string Currency, ResearchCitation Citation);
