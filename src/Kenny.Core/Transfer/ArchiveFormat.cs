using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kenny.Core.Transfer;

/// <summary>Names, limits and JSON conventions of the portable archive (docs/portable-archive.md).</summary>
internal static partial class ArchiveFormat
{
    public const string Name = "kenny-portable-archive";

    /// <summary>The version this Kenny writes. Raise it only for a change older readers would misunderstand.</summary>
    public const int CurrentVersion = 1;

    public const string Manifest = "manifest.json";
    public const string Checksums = "checksums.sha256";
    public const string Readme = "README.txt";
    public const string Originals = "files/originals/";
    public const string Derivatives = "files/derivatives/";
    public const string JobFiles = "files/jobs/";

    /// <summary>One NDJSON line; protects the reader's memory from a crafted archive.</summary>
    public const int MaxRecordBytes = 64 * 1024 * 1024;
    public const int MaxManifestBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Refuses missing, null, repeated and unknown members. A reader that meets an unknown member falls back to
    /// <see cref="Tolerant"/> and reports it, so nothing is dropped silently.
    /// </summary>
    public static readonly JsonSerializerOptions Strict = Create(JsonUnmappedMemberHandling.Disallow, indented: false);

    public static readonly JsonSerializerOptions Tolerant = Create(JsonUnmappedMemberHandling.Skip, indented: false);

    /// <summary>For the manifest, which people read.</summary>
    public static readonly JsonSerializerOptions Indented = Create(JsonUnmappedMemberHandling.Skip, indented: true);

    /// <summary>
    /// The only entry names a reader accepts. No name is ever used as a file system path: blobs are stored by their
    /// digest and job files by a checked job ID and file name.
    /// </summary>
    public static bool IsSafeName(string name) => SafeName().IsMatch(name);

    /// <summary>The job ID and file name of a job entry.</summary>
    public static bool TryJobFile(string name, out string jobId, out string file)
    {
        var match = JobFileName().Match(name);
        (jobId, file) = match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : ("", "");
        return match.Success;
    }

    /// <summary>The digest in a blob entry's name.</summary>
    public static bool TryBlob(string name, out bool original, out string sha256)
    {
        var match = BlobName().Match(name);
        original = match.Success && match.Groups[1].Value == "originals";
        sha256 = match.Success ? match.Groups[2].Value : "";
        return match.Success;
    }

    /// <summary>A file extension that lets people open an original straight from the archive.</summary>
    public static string Extension(string mediaType) => mediaType.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/tiff" => ".tif",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "image/bmp" => ".bmp",
        "text/plain" => ".txt",
        "text/csv" => ".csv",
        "text/markdown" => ".md",
        "text/html" => ".html",
        "message/rfc822" => ".eml",
        "application/rtf" or "text/rtf" => ".rtf",
        "application/msword" => ".doc",
        "application/vnd.ms-excel" => ".xls",
        "application/vnd.ms-powerpoint" => ".ppt",
        "application/vnd.oasis.opendocument.text" => ".odt",
        "application/vnd.oasis.opendocument.spreadsheet" => ".ods",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
        _ => ".bin",
    };

    static JsonSerializerOptions Create(JsonUnmappedMemberHandling unknown, bool indented) => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = indented,
        UnmappedMemberHandling = unknown,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Data, not HTML: umlauts stay readable in the archive.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false), new TextConverter() },
    };

    // PostgreSQL text cannot hold U+0000; refusing it here keeps a crafted archive from failing halfway.
    sealed class TextConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var text = reader.GetString();
            return text?.Contains('\0') == true ? throw new JsonException("Text contains a null character.") : text;
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    // \z, not $: the latter also accepts a trailing newline.
    [GeneratedRegex(@"^(manifest\.json|checksums\.sha256|README\.txt|[a-z][a-z0-9-]{0,63}(/[A-Za-z0-9][A-Za-z0-9._-]{0,127}){1,4})\z")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"^files/jobs/([0-9a-f]{32})/((?:enhanced/)?[A-Za-z0-9][A-Za-z0-9._-]{0,127})\z")]
    private static partial Regex JobFileName();

    [GeneratedRegex(@"^files/(originals|derivatives)/([0-9a-f]{64})(\.[a-z0-9]{1,8})?\z")]
    private static partial Regex BlobName();
}
