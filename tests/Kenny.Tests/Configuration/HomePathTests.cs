using Kenny.Core.Configuration;

namespace Kenny.Tests.Configuration;

public sealed class HomePathTests
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void Leading_tilde_slash_is_the_home_folder() =>
        Assert.Equal(Path.Combine(Home, ".config/kenny/context.json"), HomePath.Expand("~/.config/kenny/context.json"));

    [Theory]
    [InlineData("/config/context.json")]
    [InlineData("../../examples/context.example.json")]
    [InlineData("~user/context.json")]
    [InlineData("data/~/jobs")]
    public void Other_paths_stay_as_they_are(string path) =>
        Assert.Equal(path, HomePath.Expand(path));
}
