namespace Kenny.Core.Access;

/// <summary>The outcome of a change to an account: the account as signed in when it succeeded, else the problem.</summary>
public sealed record AccountResult(SignedInUser? Account, AccountProblem? Problem)
{
    public bool Succeeded => Problem is null;

    public static AccountResult Ok(SignedInUser account) => new(account, null);

    public static AccountResult Fail(AccountProblem problem) => new(null, problem);
}
