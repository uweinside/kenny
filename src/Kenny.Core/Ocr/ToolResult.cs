namespace Kenny.Core.Ocr;

/// <summary>How an external tool ended. <see cref="Stderr"/> is kept for tests and errors, never logged.</summary>
public sealed record ToolResult(int ExitCode, bool TimedOut, string Stderr, string Stdout = "")
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}
