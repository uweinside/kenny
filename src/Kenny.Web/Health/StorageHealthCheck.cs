using Kenny.Core.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Kenny.Web.Health;

/// <summary>
/// Readiness: the job, archive and sign-in key folders accept a write, which catches a full disk or wrong volume
/// permissions. The probe file is deleted as soon as it is closed.
/// </summary>
public sealed class StorageHealthCheck(IOptions<KennyOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var kenny = options.Value;
        foreach (var folder in new[] { kenny.Jobs.Folder, kenny.Archive.Folder, kenny.SignIn.KeyFolder })
        {
            try
            {
                await ProbeAsync(folder, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return HealthCheckResult.Unhealthy($"The folder {folder} is not writable.", e);
            }
        }
        return HealthCheckResult.Healthy();
    }

    static async Task ProbeAsync(string folder, CancellationToken cancellationToken)
    {
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.DeleteOnClose };
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            // The archive is only created with its first document, and it accepts private folders only.
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        var probe = new FileStream(Path.Combine(folder, $".ready-{Guid.NewGuid():N}"), file);
        await using (probe.ConfigureAwait(false))
        {
            await probe.WriteAsync(new byte[1], cancellationToken).ConfigureAwait(false);
            await probe.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
