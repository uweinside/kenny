namespace Kenny.Core.Ai;

/// <summary>Estimated spending of the current local day, against the daily limit.</summary>
public sealed record SpendingSummary(decimal TodayUsd, decimal DailyLimitUsd);
