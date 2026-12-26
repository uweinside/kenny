using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Kenny.Core.Data;
using Kenny.Core.Tags;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Core.Access;

/// <summary>
/// Kenny's own accounts (decision 25, docs/design.md "Sign-in and access"): creating them, checking a password at sign-in,
/// changing passwords, names and flags, and checking a session's security stamp. Passwords are hashed with ASP.NET Core
/// Identity's <see cref="PasswordHasher{TUser}"/> and never stored, logged or returned. Admin actions name the admin who
/// asks (<c>actorId</c>), checked here as well as on the page; <c>null</c> is the command in the container, which only
/// the owner of the NAS can run.
/// </summary>
public sealed partial class AccountService(
    IDbContextFactory<KennyDb> database,
    TimeProvider time,
    ILogger<AccountService> logger)
{
    /// <summary>NIST SP 800-63B: at least 8, more for a password that is the only factor; no composition rules.</summary>
    public const int MinPasswordLength = 12;

    /// <summary>Long passphrases are fine; the limit keeps hashing a huge post cheap.</summary>
    public const int MaxPasswordLength = 256;

    readonly PasswordHasher<Account> _hasher = new();

    // Unknown usernames are checked against this hash, so they take as long as a wrong password and do not reveal
    // which accounts exist.
    readonly Lazy<string> _dummyHash = new(() => new PasswordHasher<Account>().HashPassword(new Account(), RandomNumberGenerator.GetHexString(32)));

    /// <summary>Whether any account exists; the sign-in page points to the command when none does.</summary>
    public async Task<bool> AnyAsync(CancellationToken cancellationToken)
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Accounts.AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AccountSummary>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Accounts.OrderBy(a => a.NormalizedUsername)
            .Select(a => new AccountSummary(a.Id, a.Username, a.DisplayName, a.IsAdmin, a.Disabled, a.Created, a.LastSignIn))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The account's ID for a username, ignoring case, or null.</summary>
    public async Task<int?> FindIdAsync(string username, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        var normalized = Normalize(username);
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Accounts.Where(a => a.NormalizedUsername == normalized).Select(a => (int?)a.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates an account. <paramref name="displayName"/> defaults to the username.</summary>
    public Task<AccountResult> CreateAsync(string username, string? displayName, string password, bool isAdmin, int? actorId, CancellationToken cancellationToken) =>
        CreateAsync(username, displayName, password, isAdmin, actorId, UiLanguage.English, cancellationToken);

    /// <summary>
    /// Creates an account with its language. The first administrator of a new archive also gives it the default tags in
    /// that language.
    /// </summary>
    public async Task<AccountResult> CreateAsync(
        string username, string? displayName, string password, bool isAdmin, int? actorId, string language, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);
        username = username.Trim();
        displayName = string.IsNullOrWhiteSpace(displayName) ? username : displayName.Trim();
        if (!IsUsername(username))
            return AccountResult.Fail(AccountProblem.UsernameInvalid);
        if (!IsDisplayName(displayName))
            return AccountResult.Fail(AccountProblem.DisplayNameInvalid);
        if (CheckPassword(password, username) is { } weak)
            return AccountResult.Fail(weak);
        if (!UiLanguage.IsSupported(language))
            return AccountResult.Fail(AccountProblem.LanguageInvalid);

        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await RefuseActorAsync(db, actorId, cancellationToken).ConfigureAwait(false) is { } refused)
            return AccountResult.Fail(refused);
        var normalized = Normalize(username);
        if (await db.Accounts.AnyAsync(a => a.NormalizedUsername == normalized, cancellationToken).ConfigureAwait(false))
            return AccountResult.Fail(AccountProblem.UsernameTaken);

        var now = time.GetUtcNow();
        var account = new Account
        {
            Username = username,
            NormalizedUsername = normalized,
            DisplayName = displayName,
            IsAdmin = isAdmin,
            Language = language,
            SecurityStamp = NewStamp(),
            Created = now,
            Changed = now,
        };
        account.PasswordHash = _hasher.HashPassword(account, password);
        db.Accounts.Add(account);
        if (isAdmin && !await db.Accounts.AnyAsync(a => a.IsAdmin, cancellationToken).ConfigureAwait(false))
            await DefaultTags.SeedAsync(db, language, now, cancellationToken).ConfigureAwait(false);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request created the same username between the check and the save.
            return AccountResult.Fail(AccountProblem.UsernameTaken);
        }
        LogCreated(account.Id, isAdmin, actorId);
        return AccountResult.Ok(ToUser(account));
    }

    /// <summary>
    /// Checks a username and password at sign-in. Null for an unknown username, a disabled account or a wrong password,
    /// without saying which. Upgrades the hash when the hasher's parameters have grown stronger.
    /// </summary>
    public async Task<SignedInUser?> VerifyAsync(string username, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);
        var normalized = Normalize(username.Trim());
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.NormalizedUsername == normalized, cancellationToken).ConfigureAwait(false);
        if (account is null || password.Length > MaxPasswordLength)
        {
            _hasher.VerifyHashedPassword(new Account(), _dummyHash.Value, password.Length > MaxPasswordLength ? "" : password);
            return null;
        }
        var verdict = _hasher.VerifyHashedPassword(account, account.PasswordHash, password);
        if (verdict == PasswordVerificationResult.Failed || account.Disabled)
            return null;
        if (verdict == PasswordVerificationResult.SuccessRehashNeeded)
            account.PasswordHash = _hasher.HashPassword(account, password);
        account.LastSignIn = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToUser(account);
    }

    /// <summary>
    /// The account behind a session, as it is now, or null when the session must end: the account is gone or disabled,
    /// or its stamp changed (a new password, a changed admin flag).
    /// </summary>
    public async Task<SignedInUser?> CurrentAsync(int id, string stamp, CancellationToken cancellationToken)
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        return account is { Disabled: false } && string.Equals(account.SecurityStamp, stamp, StringComparison.Ordinal) ? ToUser(account) : null;
    }

    /// <summary>Changes one's own password; the current one must be given. Ends the account's other sessions.</summary>
    public async Task<AccountResult> ChangeOwnPasswordAsync(int id, string currentPassword, string newPassword, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentPassword);
        ArgumentNullException.ThrowIfNull(newPassword);
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (account is null)
            return AccountResult.Fail(AccountProblem.NotFound);
        if (currentPassword.Length > MaxPasswordLength
            || _hasher.VerifyHashedPassword(account, account.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
            return AccountResult.Fail(AccountProblem.WrongPassword);
        if (CheckPassword(newPassword, account.Username) is { } weak)
            return AccountResult.Fail(weak);
        SetPassword(account, newPassword);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogPasswordChanged(account.Id, account.Id);
        return AccountResult.Ok(ToUser(account));
    }

    /// <summary>Sets an account's password without the old one (an admin, or the command). Ends its sessions.</summary>
    public async Task<AccountResult> ResetPasswordAsync(int id, string password, int? actorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await RefuseActorAsync(db, actorId, cancellationToken).ConfigureAwait(false) is { } refused)
            return AccountResult.Fail(refused);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (account is null)
            return AccountResult.Fail(AccountProblem.NotFound);
        if (CheckPassword(password, account.Username) is { } weak)
            return AccountResult.Fail(weak);
        SetPassword(account, password);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogPasswordChanged(account.Id, actorId);
        return AccountResult.Ok(ToUser(account));
    }

    /// <summary>Changes one's own display name. The stamp stays, so sessions go on.</summary>
    public async Task<AccountResult> SetDisplayNameAsync(int id, string displayName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        displayName = displayName.Trim();
        if (!IsDisplayName(displayName))
            return AccountResult.Fail(AccountProblem.DisplayNameInvalid);
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (account is null)
            return AccountResult.Fail(AccountProblem.NotFound);
        account.DisplayName = displayName;
        account.Changed = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return AccountResult.Ok(ToUser(account));
    }

    /// <summary>Changes one's own web UI language. The security stamp stays, so sessions on other devices go on.</summary>
    public async Task<AccountResult> SetLanguageAsync(int id, string language, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(language);
        if (!UiLanguage.IsSupported(language))
            return AccountResult.Fail(AccountProblem.LanguageInvalid);
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (account is null)
            return AccountResult.Fail(AccountProblem.NotFound);
        account.Language = language;
        account.Changed = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return AccountResult.Ok(ToUser(account));
    }

    /// <summary>
    /// Disables or enables an account (admins only). A disabled account's sessions end. Admins cannot disable themselves,
    /// so the last enabled admin always stays.
    /// </summary>
    public Task<AccountResult> SetDisabledAsync(int id, bool disabled, int actorId, CancellationToken cancellationToken) =>
        ChangeFlagAsync(id, actorId, a => a.Disabled = disabled, disabled ? "disabled" : "enabled", cancellationToken);

    /// <summary>Gives or takes the admin flag (admins only), never one's own, so the last admin always stays.</summary>
    public Task<AccountResult> SetAdminAsync(int id, bool isAdmin, int actorId, CancellationToken cancellationToken) =>
        ChangeFlagAsync(id, actorId, a => a.IsAdmin = isAdmin, isAdmin ? "made admin" : "no longer admin", cancellationToken);

    async Task<AccountResult> ChangeFlagAsync(int id, int actorId, Action<Account> change, string what, CancellationToken cancellationToken)
    {
        if (id == actorId)
            return AccountResult.Fail(AccountProblem.OwnAccount);
        await using var db = await database.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await RefuseActorAsync(db, actorId, cancellationToken).ConfigureAwait(false) is { } refused)
            return AccountResult.Fail(refused);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (account is null)
            return AccountResult.Fail(AccountProblem.NotFound);
        change(account);
        account.SecurityStamp = NewStamp();
        account.Changed = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogFlagChanged(account.Id, what, actorId);
        return AccountResult.Ok(ToUser(account));
    }

    /// <summary>Why a password may not be used, or null.</summary>
    public static AccountProblem? CheckPassword(string password, string username)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(username);
        if (password.Length < MinPasswordLength)
            return AccountProblem.PasswordTooShort;
        if (password.Length > MaxPasswordLength)
            return AccountProblem.PasswordTooLong;
        if (string.Equals(password.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase))
            return AccountProblem.PasswordIsUsername;
        return null;
    }

    public static bool IsUsername(string username) => UsernamePattern().IsMatch(username);

    internal static bool IsDisplayName(string name) => name.Length is > 0 and <= 100;

    internal static string Normalize(string username) => username.ToUpperInvariant();

    internal static string NewStamp() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    void SetPassword(Account account, string password)
    {
        account.PasswordHash = _hasher.HashPassword(account, password);
        account.SecurityStamp = NewStamp();
        account.Changed = time.GetUtcNow();
    }

    // An admin action from the page needs an enabled admin; the command in the container needs none.
    static async Task<AccountProblem?> RefuseActorAsync(KennyDb db, int? actorId, CancellationToken cancellationToken)
    {
        if (actorId is not { } id)
            return null;
        var isAdmin = await db.Accounts.AnyAsync(a => a.Id == id && a.IsAdmin && !a.Disabled, cancellationToken).ConfigureAwait(false);
        return isAdmin ? null : AccountProblem.NotAdmin;
    }

    static SignedInUser ToUser(Account account) =>
        new(account.Id, account.Username, account.DisplayName, account.IsAdmin, account.SecurityStamp, account.Language);

    [GeneratedRegex(@"^[\p{L}\p{N}._@-]{1,64}$")]
    private static partial Regex UsernamePattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} created, admin {IsAdmin}, by account {ActorId}")]
    partial void LogCreated(int accountId, bool isAdmin, int? actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password of account {AccountId} changed by account {ActorId}")]
    partial void LogPasswordChanged(int accountId, int? actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} {Change} by account {ActorId}")]
    partial void LogFlagChanged(int accountId, string change, int? actorId);
}
