using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Jobs;

/// <summary>Creates small previews from committed images without running on the scanner or processing locks.</summary>
public sealed partial class CapturePreviews(JobFolders folders, ILogger<CapturePreviews> logger)
{
    public byte[]? Thumbnail(string jobId, int number)
    {
        if (folders.Page(jobId, number) is not { } file || !JobFolders.IsPageImage(file))
            return null;
        try
        {
            using var source = System.IO.File.OpenRead(file);
            using var image = new MagickImage(source);
            image.Thumbnail(new MagickGeometry(240, 320) { Greater = true });
            return image.ToByteArray(MagickFormat.Jpeg);
        }
        catch (Exception ex) when (ex is IOException or MagickException)
        {
            LogPreviewFailed(jobId, number, ex.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: no preview for page {Number}: {ErrorType}")]
    partial void LogPreviewFailed(string jobId, int number, string errorType);
}
