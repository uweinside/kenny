using Kenny.Core.Configuration;
using Kenny.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Jobs;

public sealed class JobFoldersTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly JobFolders _folders;

    public JobFoldersTests()
    {
        var options = new KennyOptions();
        options.Jobs.Folder = Path.Combine(_temp.Path, "jobs");
        _folders = new JobFolders(Options.Create(options));
        _folders.EnsureRoot();
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("../etc")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("")]
    public void Ids_that_kenny_does_not_create_are_refused(string id) =>
        Assert.Throws<ArgumentException>(() => _folders.Create(id));

    [Fact]
    public void Job_folders_are_private()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        if (OperatingSystem.IsWindows())
            return; // Tells the analyser what SkipWhen already ensures.
        var id = JobFolders.NewId();

        _folders.Create(id);

        var mode = File.GetUnixFileMode(Path.Combine(_folders.Root, id));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
    }

    [Fact]
    public async Task Pages_are_listed_in_page_order_and_replaced_in_place()
    {
        var id = JobFolders.NewId();
        _folders.Create(id);

        for (var page = 1; page <= 10; page++)
            await _folders.WritePageAsync(id, page, [(byte)page], "image/jpeg", Ct);
        await _folders.WritePageAsync(id, 10, [42], "application/pdf", Ct);

        var pages = _folders.Pages(id);
        Assert.Equal(10, pages.Count);
        Assert.Equal("page-010.pdf", Path.GetFileName(pages[^1]));
        Assert.Equal([42], await File.ReadAllBytesAsync(pages[^1], Ct));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_folders.Root, id), ".tmp-*"));
    }

    public void Dispose() => _temp.Dispose();
}
