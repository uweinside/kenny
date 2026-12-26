namespace Kenny.Core.Ai;

/// <summary>An estimated cost held in the shared daily budget while a paid request is in flight.</summary>
public sealed record SpendingReservation(long CostId, decimal EstimateUsd);
