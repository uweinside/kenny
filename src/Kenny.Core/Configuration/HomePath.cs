namespace Kenny.Core.Configuration;

/// <summary>Expands a leading <c>~/</c> to the home folder, so development settings need no user name.</summary>
public static class HomePath
{
    public static string Expand(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
}
