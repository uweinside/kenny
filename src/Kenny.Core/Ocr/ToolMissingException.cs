namespace Kenny.Core.Ocr;

/// <summary>A command-line tool kenny needs is not installed.</summary>
public sealed class ToolMissingException : Exception
{
    public ToolMissingException()
    {
    }

    public ToolMissingException(string message) : base(message)
    {
    }

    public ToolMissingException(string tool, Exception innerException) : base($"The tool '{tool}' is not installed or not on the PATH.", innerException)
    {
        Tool = tool;
    }

    public string Tool { get; } = "";
}
