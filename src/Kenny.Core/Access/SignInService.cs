using Microsoft.Extensions.Logging;

namespace Kenny.Core.Access;

/// <summary>
/// Signs a person in with their Kenny account (decision 25, docs/design.md "Sign-in and access"), throttled per username
/// and per client. The password is never stored or logged.
/// </summary>
public sealed partial class SignInService(
    AccountService accounts,
    SignInThrottle throttle,
    ILogger<SignInService> logger)
{
    /// <param name="username">As typed; matched ignoring case.</param>
    /// <param name="password">Used for this one check only.</param>
    /// <param name="client">The client's address, for the rate limit.</param>
    /// <param name="cancellationToken">Stops the check.</param>
    public async Task<SignInResult> SignInAsync(string? username, string? password, string client, CancellationToken cancellationToken)
    {
        username = username?.Trim();
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            return new SignInResult(SignInOutcome.Incomplete);
        if (throttle.IsBlocked(client, username))
        {
            LogThrottled();
            return new SignInResult(SignInOutcome.TooManyAttempts);
        }

        var user = await accounts.VerifyAsync(username, password, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            throttle.Failed(client, username);
            LogRefused();
            return new SignInResult(SignInOutcome.WrongCredentials);
        }

        throttle.Succeeded(username);
        LogSignedIn(user.Id);
        return new SignInResult(SignInOutcome.SignedIn, user);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} signed in")]
    partial void LogSignedIn(int accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused")]
    partial void LogRefused();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in throttled after too many failed attempts")]
    partial void LogThrottled();
}
