using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Kenny.Core.Ocr;

/// <summary>
/// Runs a command-line tool such as <c>ocrmypdf</c>: arguments through <see cref="ProcessStartInfo.ArgumentList"/>
/// (never a shell string), a timeout, cancellation that kills the whole process tree, and stderr captured but not logged,
/// because tools may echo document text.
/// </summary>
public sealed partial class ExternalTool(ILogger<ExternalTool> logger)
{
    /// <summary>Runs <paramref name="fileName"/>. Throws <see cref="ToolMissingException"/> when it is not installed.</summary>
    public async Task<ToolResult> RunAsync(string fileName, IEnumerable<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var tool = Path.GetFileName(fileName);
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        LogStarting(tool, start.ArgumentList.Count);

        using var process = new Process { StartInfo = start };
        var stderr = new StringBuilder();
        var stdout = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            // Bounded, so a chatty tool cannot fill memory.
            if (e.Data is not null && stderr.Length < 64 * 1024)
                stderr.AppendLine(e.Data);
        };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && stdout.Length < 64 * 1024)
                stdout.AppendLine(e.Data);
        };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new ToolMissingException(fileName, ex);
        }
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await process.WaitForExitAsync(timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var seconds = (long)timeout.TotalSeconds;
            LogTimeout(tool, seconds);
            return new ToolResult(-1, true, stderr.ToString(), stdout.ToString());
        }
        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogFinished(tool, process.ExitCode, elapsed);
        return new ToolResult(process.ExitCode, false, stderr.ToString(), stdout.ToString());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Tool} exited with {ExitCode} after {ElapsedMs} ms")]
    partial void LogFinished(string tool, int exitCode, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Tool} was stopped after the timeout of {TimeoutSeconds} s")]
    partial void LogTimeout(string tool, long timeoutSeconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "External tool {Tool} starting with {ArgumentCount} arguments")]
    partial void LogStarting(string tool, int argumentCount);
}
