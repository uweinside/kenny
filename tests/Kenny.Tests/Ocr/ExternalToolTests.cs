using Kenny.Core.Ocr;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kenny.Tests.Ocr;

public sealed class ExternalToolTests
{
    readonly ExternalTool _tool = new(NullLogger<ExternalTool>.Instance);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Arguments_are_passed_one_by_one_without_a_shell()
    {
        Assert.SkipUnless(Tools.Has("sh"), "Needs sh.");

        // A shell string would expand $HOME and split on the space.
        var result = await _tool.RunAsync("sh", ["-c", "test \"$1\" = '$HOME a' || exit 7; echo done >&2", "sh", "$HOME a"], Path.GetTempPath(), TimeSpan.FromSeconds(10), Ct);

        Assert.True(result.Succeeded, result.Stderr);
        Assert.Contains("done", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exit_code_is_reported()
    {
        Assert.SkipUnless(Tools.Has("sh"), "Needs sh.");

        var result = await _tool.RunAsync("sh", ["-c", "exit 3"], Path.GetTempPath(), TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Tool_that_runs_too_long_is_stopped()
    {
        Assert.SkipUnless(Tools.Has("sleep"), "Needs sleep.");

        var result = await _tool.RunAsync("sleep", ["30"], Path.GetTempPath(), TimeSpan.FromMilliseconds(200), Ct);

        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task Missing_tool_is_reported_as_such()
    {
        var ex = await Assert.ThrowsAsync<ToolMissingException>(() =>
            _tool.RunAsync("kenny-no-such-tool", [], Path.GetTempPath(), TimeSpan.FromSeconds(5), Ct));

        Assert.Equal("kenny-no-such-tool", ex.Tool);
    }
}
