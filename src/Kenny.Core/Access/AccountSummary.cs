namespace Kenny.Core.Access;

/// <summary>An account as the accounts page lists it; no password hash, no stamp.</summary>
public sealed record AccountSummary(int Id, string Username, string DisplayName, bool IsAdmin, bool Disabled, DateTimeOffset Created, DateTimeOffset? LastSignIn);
