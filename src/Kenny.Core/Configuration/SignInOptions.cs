namespace Kenny.Core.Configuration;

/// <summary>Sign-in settings (docs/design.md, "Sign-in and access").</summary>
public sealed class SignInOptions
{
    /// <summary>Data protection keys that encrypt the sign-in cookie. On the volume, so sessions survive a new container.</summary>
    public string KeyFolder { get; set; } = "/data/keys";

    /// <summary>How long a device stays signed in after its last visit.</summary>
    public int SessionDays { get; set; } = 30;
}
