namespace Kenny.Core.Data;

internal static class StoragePathSafety
{
    public static void CheckAncestors(string path)
    {
        for (var current = Path.TrimEndingDirectorySeparator(path); current is not null;
            current = Path.GetDirectoryName(current))
        {
            if (new FileInfo(current).LinkTarget is not null
                || (Directory.Exists(current) || File.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Document storage cannot contain symbolic links.");
        }
    }

    public static void CheckDirectoryTree(string folder)
    {
        if ((File.GetAttributes(folder) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            throw new IOException("Job storage requires directories, not symbolic links.");
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Job storage cannot contain symbolic links.");
            if ((attributes & FileAttributes.Directory) != 0)
                CheckDirectoryTree(entry);
        }
    }
}
