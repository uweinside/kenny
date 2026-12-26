namespace Kenny.Core.Tags;

/// <summary>The outcome of a no-cost sample preparation.</summary>
public sealed record TagTrialPreparation(TagTrialPlan? Plan, TagTrialProblem? Problem, TagProblem? DefinitionProblem = null);
