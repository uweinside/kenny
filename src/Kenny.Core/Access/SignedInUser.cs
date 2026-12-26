namespace Kenny.Core.Access;

/// <summary>
/// What Kenny keeps about a signed-in person in the cookie: account ID, username, display name, UI language, whether
/// they are an admin, and the security stamp, which <see cref="AccountService.CurrentAsync"/> compares on every request.
/// </summary>
public sealed record SignedInUser(
    int Id,
    string Username,
    string DisplayName,
    bool IsAdmin,
    string SecurityStamp,
    string Language = UiLanguage.English);
