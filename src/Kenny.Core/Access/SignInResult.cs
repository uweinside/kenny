namespace Kenny.Core.Access;

/// <summary>The outcome of a sign-in attempt; <see cref="User"/> is set only when signed in.</summary>
public sealed record SignInResult(SignInOutcome Outcome, SignedInUser? User = null);
