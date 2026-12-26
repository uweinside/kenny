using System.Reflection;

namespace Kenny.Core.Transfer;

/// <summary>The release this Kenny was built as, from the <c>VERSION</c> file, with the commit when the build knew it.</summary>
internal static class KennyVersion
{
    public static string Current { get; } =
        typeof(KennyVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
