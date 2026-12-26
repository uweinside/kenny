using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kenny.Core.Transfer;

namespace Kenny.Tests.Transfer;

/// <summary>An archive in memory that a test can take apart, change and pack again, with or without valid checksums.</summary>
internal sealed class ArchiveFile
{
    readonly Dictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

    public IEnumerable<string> Names => _entries.Keys;

    public byte[] this[string name]
    {
        get => _entries[name];
        set => _entries[name] = value;
    }

    public static async Task<ArchiveFile> ReadAsync(string path)
    {
        var file = new ArchiveFile();
        await using var zip = await ZipFile.OpenReadAsync(path, TestContext.Current.CancellationToken);
        foreach (var entry in zip.Entries)
        {
            await using var stream = await entry.OpenAsync(TestContext.Current.CancellationToken);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, TestContext.Current.CancellationToken);
            file[entry.FullName] = bytes.ToArray();
        }
        return file;
    }

    public string Text(string name) => Encoding.UTF8.GetString(_entries[name]);

    public void Remove(string name) => _entries.Remove(name);

    public void EditManifest(Action<JsonObject> edit)
    {
        var manifest = JsonNode.Parse(_entries[ArchiveFormat.Manifest])!.AsObject();
        edit(manifest);
        _entries[ArchiveFormat.Manifest] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
    }

    /// <summary>Changes one record of a data file.</summary>
    public void EditRecord(string name, int index, Action<JsonObject> edit)
    {
        var lines = Text(name).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var record = JsonNode.Parse(lines[index])!.AsObject();
        edit(record);
        lines[index] = record.ToJsonString();
        SetLines(name, lines);
    }

    public void SetLines(string name, IEnumerable<string> lines) => _entries[name] = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));

    /// <summary>Makes every checksum, size and count fit the current contents, as a careful forger would.</summary>
    public ArchiveFile Seal()
    {
        EditManifest(manifest =>
        {
            foreach (var data in manifest["data"]!.AsArray().Select(d => d!.AsObject()).Where(d => _entries.ContainsKey(d["path"]!.GetValue<string>())))
            {
                var bytes = _entries[data["path"]!.GetValue<string>()];
                data["records"] = bytes.Count(b => b == '\n');
                data["bytes"] = bytes.Length;
                data["sha256"] = Hash(bytes);
            }
            var listed = _entries.Where(e => e.Key is not (ArchiveFormat.Manifest or ArchiveFormat.Checksums)).ToList();
            _entries[ArchiveFormat.Checksums] = Encoding.UTF8.GetBytes(string.Concat(listed.Select(e => $"{Hash(e.Value)}  {e.Key}\n")));
            manifest["checksums"]!["files"] = listed.Count;
            manifest["checksums"]!["sha256"] = Hash(_entries[ArchiveFormat.Checksums]);
        });
        return this;
    }

    public string Write(string path, Action<ZipArchive>? also = null)
    {
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in _entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
        also?.Invoke(zip);
        return path;
    }

    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
