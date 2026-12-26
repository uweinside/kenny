using System.Text.Json;
using System.Text.Json.Serialization;
using Kenny.Core.Jobs;

namespace Kenny.Web.Access;

/// <summary><c>kenny archive backfill-done</c>: repeatably files accepted jobs and prints a private-data-safe report.</summary>
public sealed class ArchiveCommand(DoneJobBackfill backfill, TextWriter output)
{
    public const string Name = "archive";

    const string Usage = """
        Usage:
          kenny archive backfill-done
        The JSON report contains only job/document IDs and field or artifact names.
        """;

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Runs the command after <c>archive</c>; returns 1 when required job material is missing.</summary>
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args is not ["backfill-done"])
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return 2;
        }
        var report = await backfill.BackfillAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(JsonSerializer.Serialize(report, Json)).ConfigureAwait(false);
        return report.Skipped == 0 ? 0 : 1;
    }
}
