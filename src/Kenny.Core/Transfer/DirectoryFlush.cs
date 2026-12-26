using System.Runtime.InteropServices;
using System.Text;

namespace Kenny.Core.Transfer;

/// <summary>
/// Forces the names in a folder to the disk. On Linux, flushing a file promises only its content, not that its folder
/// lists it after a power failure. .NET cannot open a folder for this.
/// </summary>
internal static class DirectoryFlush
{
    const int ReadOnly = 0;

    // Some network file systems cannot flush a folder; they write names at once.
    const int InvalidArgument = 22;
    const int NotSupported = 95;

    public static void Flush(string folder)
    {
        if (OperatingSystem.IsWindows())
            return;
        var handle = open(Encoding.UTF8.GetBytes(folder + '\0'), ReadOnly);
        if (handle < 0)
            throw new IOException("A folder could not be opened to flush it.", Marshal.GetLastPInvokeError());
        try
        {
            if (fsync(handle) != 0 && Marshal.GetLastPInvokeError() is var error and not (InvalidArgument or NotSupported))
                throw new IOException("A folder could not be flushed.", error);
        }
        finally
        {
            _ = close(handle);
        }
    }

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    static extern int open(byte[] path, int flags);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    static extern int fsync(int handle);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    static extern int close(int handle);
}
