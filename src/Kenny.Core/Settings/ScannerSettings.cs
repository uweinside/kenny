using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Settings;

/// <summary>Probes and manages the complete scanner list saved in settings.</summary>
public sealed class ScannerSettings(
    SettingsStore store,
    ScannerSettingsGate gate,
    ScannerProbe probe,
    IDbContextFactory<KennyDb> databases,
    IOptionsMonitor<KennyOptions> options)
{
    /// <summary>A snapshot used to detect changes made by another settings session.</summary>
    public string Snapshot => JsonSerializer.Serialize(new { store.ScannerRevision, options.CurrentValue.Scanners });

    /// <summary>Returns a detached copy of the scanners currently in effect.</summary>
    public IReadOnlyList<ScannerOptions> Scanners =>
        JsonSerializer.Deserialize<List<ScannerOptions>>(JsonSerializer.Serialize(options.CurrentValue.Scanners))
            ?? throw new InvalidOperationException("Scanner settings could not be read.");

    /// <summary>Checks an IP address using the scanner's configured eSCL root.</summary>
    public async Task<ScannerSettingsResult> ProbeAsync(string address, string port, bool https, string esclRoot, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(address.Trim(), out var ip)
            || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip)
            || IPAddress.Broadcast.Equals(ip) || ip.IsIPv6Multicast
            || (ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes()[0] is >= 224 and <= 239)
            || (port.Length > 0 && (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535))
            || !IsRoot(esclRoot))
            return new(Problem: ScannerSettingsProblem.InvalidAddress);

        var uri = new UriBuilder(https ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, ip.ToString())
        {
            Port = port.Length == 0 ? -1 : int.Parse(port, CultureInfo.InvariantCulture),
        }.Uri;
        var scanner = new ScannerOptions { Name = ip.ToString(), Url = uri.GetLeftPart(UriPartial.Authority), EsclRoot = esclRoot };
        var result = await probe.ProbeAsync(scanner, options.CurrentValue.Presets, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure)
            return new(ProbeFailure: failure);
        if (result.Capabilities is not { } caps || (caps.Platen is null && caps.AdfSimplex is null && caps.AdfDuplex is null))
            return new(ProbeFailure: Escl.ProbeFailure.InvalidResponse);
        scanner.Capabilities = caps;
        scanner.Name = string.IsNullOrWhiteSpace(caps.MakeAndModel) ? ip.ToString() : caps.MakeAndModel;
        return new(scanner);
    }

    /// <summary>Probes again and saves an addition or edit if the snapshot is still current.</summary>
    public async Task<ScannerSettingsResult> SaveAsync(
        string address, string port, bool https, string name, string? originalName, string snapshot, string changedBy, CancellationToken cancellationToken)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 100)
            return new(Problem: ScannerSettingsProblem.InvalidName);

        var original = originalName is null ? null : Scanners.FirstOrDefault(s => string.Equals(s.Name, originalName, StringComparison.OrdinalIgnoreCase));
        if (originalName is not null && original is null)
            return new(Problem: ScannerSettingsProblem.Changed);
        var checkedScanner = await ProbeAsync(address, port, https, original?.EsclRoot ?? "/eSCL", cancellationToken).ConfigureAwait(false);
        if (!checkedScanner.Succeeded)
            return checkedScanner;
        var scanner = checkedScanner.Scanner ?? throw new InvalidOperationException("A successful scanner probe returned no scanner.");
        scanner.Name = name;

        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (snapshot != Snapshot)
                return new(Problem: ScannerSettingsProblem.Changed);
            var scanners = Scanners.ToList();
            original = originalName is null ? null : scanners.Find(s => string.Equals(s.Name, originalName, StringComparison.OrdinalIgnoreCase));
            if (originalName is not null && original is null)
                return new(Problem: ScannerSettingsProblem.Changed);
            if (scanners.Any(s => s != original && string.Equals(s.Name, scanner.Name, StringComparison.OrdinalIgnoreCase)))
                return new(Problem: ScannerSettingsProblem.DuplicateName);
            if (scanners.Any(s => s != original && Uri.TryCreate(s.Url, UriKind.Absolute, out var existing)
                && Uri.Compare(existing, new Uri(scanner.Url), UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0))
                return new(Problem: ScannerSettingsProblem.DuplicateAddress);
            if (original is not null && (original.Name != scanner.Name || original.Url != scanner.Url || original.EsclRoot != scanner.EsclRoot)
                && await InUseAsync(original.Name, cancellationToken).ConfigureAwait(false))
                return new(Problem: ScannerSettingsProblem.InUse);

            if (original is not null)
                scanners.Remove(original);
            scanners.Add(scanner);
            if (!ValidConfiguration(scanners))
                return new(Problem: ScannerSettingsProblem.InvalidConfiguration);
            await store.SaveScannersAsync(scanners, original?.Name, scanner.Name, changedBy, cancellationToken).ConfigureAwait(false);
            return new(scanner);
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    /// <summary>Removes a scanner unless a capture still depends on it.</summary>
    public async Task<ScannerSettingsResult> RemoveAsync(string name, string snapshot, string changedBy, CancellationToken cancellationToken)
    {
        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (snapshot != Snapshot)
                return new(Problem: ScannerSettingsProblem.Changed);
            var scanners = Scanners.ToList();
            var scanner = scanners.Find(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (scanner is null)
                return new(Problem: ScannerSettingsProblem.Changed);
            if (await InUseAsync(scanner.Name, cancellationToken).ConfigureAwait(false))
                return new(Problem: ScannerSettingsProblem.InUse);
            scanners.Remove(scanner);
            if (!ValidConfiguration(scanners))
                return new(Problem: ScannerSettingsProblem.InvalidConfiguration);
            await store.SaveScannersAsync(scanners, scanner.Name, null, changedBy, cancellationToken).ConfigureAwait(false);
            return new();
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    async Task<bool> InUseAsync(string name, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var scanners = await db.Jobs.Where(j => j.State == JobState.Scanning).Select(j => j.Scanner)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return scanners.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    bool ValidConfiguration(IReadOnlyList<ScannerOptions> scanners)
    {
        var candidate = JsonSerializer.Deserialize<KennyOptions>(JsonSerializer.Serialize(options.CurrentValue))
            ?? throw new InvalidOperationException("The current configuration could not be copied.");
        candidate.Scanners.Clear();
        foreach (var scanner in scanners)
            candidate.Scanners.Add(scanner);
        return KennyOptionsValidator.Check(candidate).Count == 0;
    }

    static bool IsRoot(string root) =>
        root.StartsWith('/') && !root.StartsWith("//", StringComparison.Ordinal)
        && !root.Contains('?', StringComparison.Ordinal) && !root.Contains('#', StringComparison.Ordinal)
        && !root.Contains('\\', StringComparison.Ordinal);
}
