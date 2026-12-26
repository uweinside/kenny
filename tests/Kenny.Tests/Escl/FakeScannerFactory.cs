using Kenny.FakeScanner;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Escl;

/// <summary>The fake eSCL scanner in memory, with profile settings from the test.</summary>
public sealed class FakeScannerFactory(IReadOnlyDictionary<string, string?>? settings = null) : WebApplicationFactory<FakeScannerProfile>
{
    /// <summary>Releases one delayed response on the scanner's current job.</summary>
    public async Task ReleasePageAsync(CancellationToken cancellationToken)
    {
        var jobs = Services.GetRequiredService<FakeJobs>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (jobs.All.SingleOrDefault(job => job.State == "Processing") is { } current)
            {
                current.ReadyAt = DateTimeOffset.MinValue;
                return;
            }
            await Task.Delay(20, deadline.Token);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Testing");
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            builder.UseSetting($"{FakeScannerProfile.Section}:{key}", value);
    }
}
