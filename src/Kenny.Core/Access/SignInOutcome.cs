namespace Kenny.Core.Access;

/// <summary>What a sign-in attempt came to. The UI turns each into a message.</summary>
public enum SignInOutcome
{
    SignedIn,
    /// <summary>Username or password empty.</summary>
    Incomplete,
    /// <summary>Unknown username, wrong password or a disabled account; deliberately not told apart.</summary>
    WrongCredentials,
    /// <summary>Too many failed attempts from this device or for this username; try again later.</summary>
    TooManyAttempts,
}
