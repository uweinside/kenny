namespace Kenny.Core.Access;

/// <summary>
/// A person who may sign in to Kenny (decision 25, docs/design.md "Sign-in and access"). The password is kept only as a
/// salted hash from <see cref="Microsoft.AspNetCore.Identity.PasswordHasher{TUser}"/>; the security stamp changes whenever
/// the password, the admin flag or the disabled flag changes, which ends the account's sessions on every device.
/// </summary>
public sealed class Account
{
    public int Id { get; set; }

    /// <summary>As entered when the account was created; shown and recorded in jobs.</summary>
    public string Username { get; set; } = "";

    /// <summary><see cref="Username"/> in upper case: usernames are unique and matched ignoring case.</summary>
    public string NormalizedUsername { get; set; } = "";

    public string DisplayName { get; set; } = "";

    /// <summary>The account's web UI language.</summary>
    public string Language { get; set; } = UiLanguage.English;

    public string PasswordHash { get; set; } = "";

    /// <summary>Admins manage accounts; every account may use the rest of Kenny.</summary>
    public bool IsAdmin { get; set; }

    /// <summary>A disabled account cannot sign in, and its sessions end.</summary>
    public bool Disabled { get; set; }

    public string SecurityStamp { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset Changed { get; set; }

    public DateTimeOffset? LastSignIn { get; set; }

    public string? LastScanner { get; set; }
    public string? LastPreset { get; set; }

    /// <summary>
    /// The paid AI amount that belongs to this local day but whose cost history was erased by a data reset.
    /// It is an aggregate guard, never request provenance, and all accounts carry the same current value.
    /// </summary>
    public long DailySpendFloorMicroUsd { get; set; }

    /// <summary>The local date to which <see cref="DailySpendFloorMicroUsd"/> belongs.</summary>
    public DateOnly? DailySpendFloorDate { get; set; }
}
