namespace Kenny.Core.Access;

/// <summary>Why a change to an account was refused. The UI and the command turn each into a message.</summary>
public enum AccountProblem
{
    /// <summary>Empty, longer than 64 characters, or with characters other than letters, digits and <c>. _ - @</c>.</summary>
    UsernameInvalid,
    /// <summary>Another account has this username, ignoring case.</summary>
    UsernameTaken,
    /// <summary>Empty or longer than 100 characters.</summary>
    DisplayNameInvalid,
    /// <summary>Not one of the UI languages Kenny supports.</summary>
    LanguageInvalid,
    /// <summary>Shorter than <see cref="AccountService.MinPasswordLength"/> characters.</summary>
    PasswordTooShort,
    /// <summary>Longer than <see cref="AccountService.MaxPasswordLength"/> characters.</summary>
    PasswordTooLong,
    /// <summary>The password is the username, ignoring case.</summary>
    PasswordIsUsername,
    /// <summary>The current password given with a change of one's own password is wrong.</summary>
    WrongPassword,
    NotFound,
    /// <summary>The person asking is not an admin.</summary>
    NotAdmin,
    /// <summary>Admins do not disable themselves or take their own admin flag; another admin does.</summary>
    OwnAccount,
}
