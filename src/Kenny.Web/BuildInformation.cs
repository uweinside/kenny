using System.Globalization;
using System.Reflection;

namespace Kenny.Web;

/// <summary>Build-time information embedded in the web assembly.</summary>
public sealed record BuildInformation(DateTimeOffset? BuiltAt, string? Commit)
{
    public static BuildInformation Current { get; } = FromMetadata(
        typeof(BuildInformation).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>());

    public static BuildInformation FromMetadata(IEnumerable<AssemblyMetadataAttribute> metadata)
    {
        var attributes = metadata.ToArray();
        var date = attributes.FirstOrDefault(attribute => attribute.Key == "BuildDateUtc")?.Value;
        var commit = attributes.FirstOrDefault(attribute => attribute.Key == "SourceRevision")?.Value;
        var builtAt = DateTimeOffset.TryParseExact(date, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
        return new BuildInformation(builtAt, string.IsNullOrWhiteSpace(commit) ? null : commit);
    }
}
