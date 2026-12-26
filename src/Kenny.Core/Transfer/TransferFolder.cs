using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Transfer;

/// <summary>The private folder for exports, uploads and work in progress. Nothing here is served as a static file.</summary>
public sealed class TransferFolder(IOptions<KennyOptions> options)
{
    /// <summary>Space that a transfer leaves free, so that it never stops PostgreSQL or a scan.</summary>
    internal const long Reserve = 1L << 30;

    const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // Linux reports a full disk or quota as the plain error number.
    const int NoSpace = 28;
    const int QuotaExceeded = 122;

    internal TransferOptions Limits => options.Value.Transfer;

    /// <summary>Finished exports.</summary>
    internal string Exports => Create("exports");

    /// <summary>The uploaded archive.</summary>
    internal string Upload => Create("upload");

    /// <summary>Copies of open jobs while an export runs; emptied when Kenny starts.</summary>
    internal string Work => Create("work");

    /// <summary>The free space where a folder is or will be; tests replace it.</summary>
    internal Func<string, long> FreeSpace { get; set; } = static folder =>
    {
        while (!Directory.Exists(folder))
            folder = Path.GetDirectoryName(folder) ?? throw new IOException("The folder is on no known volume.");
        return new DriveInfo(folder).AvailableFreeSpace;
    };

    /// <summary>Refuses an operation that would not leave <see cref="Reserve"/> free.</summary>
    internal void RequireSpace(string folder, long bytes)
    {
        if (FreeSpace(folder) - Reserve < bytes)
            throw new TransferException(TransferProblem.NotEnoughSpace);
    }

    /// <summary>Writes a small file that only Kenny can read, replacing it as a whole.</summary>
    internal static async Task WriteAsync(string path, string text, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(temporary, options))
            await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    internal static bool IsDiskFull(IOException exception) => exception.HResult is NoSpace or QuotaExceeded;

    internal void EmptyWork()
    {
        var work = Work;
        foreach (var folder in Directory.EnumerateDirectories(work))
            Directory.Delete(folder, recursive: true);
        foreach (var file in Directory.EnumerateFiles(work))
            File.Delete(file);
    }

    string Create(string name)
    {
        var root = Path.GetFullPath(options.Value.Transfer.Folder);
        StoragePathSafety.CheckAncestors(root);
        var folder = Path.Combine(root, name);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
            return folder;
        }
        Directory.CreateDirectory(root, Private);
        Directory.CreateDirectory(folder, Private);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || (File.GetUnixFileMode(folder) & ~Private) != 0)
            throw new IOException("The transfer folder requires private directories, not links.");
        return folder;
    }
}
