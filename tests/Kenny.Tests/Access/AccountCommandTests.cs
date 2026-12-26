using Kenny.Core.Documents;
using Kenny.Core.Tags;
using Kenny.Tests.Jobs;
using Kenny.Web.Access;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Access;

public sealed class AccountCommandTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(int Code, string Output)> RunAsync(JobHarness harness, string input, params string[] args)
    {
        using var reader = new StringReader(input);
        await using var writer = new StringWriter();
        var code = await new AccountCommand(harness.Accounts, reader, writer, interactive: false).RunAsync(args, Ct);
        return (code, writer.ToString());
    }

    [Fact]
    public async Task Add_creates_the_first_admin_with_a_password_read_twice()
    {
        await using var harness = new JobHarness();

        var (code, output) = await RunAsync(harness, "lange-passphrase-1\nlange-passphrase-1\n", "add", "erika", "--admin", "--name", "Erika Muster");

        Assert.Equal(0, code);
        Assert.Contains("Account erika created (admin).", output, StringComparison.Ordinal);
        Assert.DoesNotContain("lange-passphrase-1", output, StringComparison.Ordinal);
        var signedIn = await harness.Accounts.VerifyAsync("erika", "lange-passphrase-1", Ct);
        Assert.True(signedIn?.IsAdmin);
        Assert.Equal("Erika Muster", signedIn?.DisplayName);
    }

    [Fact]
    public async Task The_language_of_the_first_admin_is_that_of_the_default_tags()
    {
        await using var harness = new JobHarness();
        await harness.PrepareAsync();
        const string Password = "lange-passphrase-1\nlange-passphrase-1\n";

        Assert.Equal(2, (await RunAsync(harness, Password, "add", "erika", "--admin", "--language", "fr")).Code);
        Assert.Equal(0, (await RunAsync(harness, Password, "add", "max")).Code);
        await using (var before = harness.Database())
            Assert.False(await before.Set<DocumentTag>().AnyAsync(Ct));
        Assert.Equal(0, (await RunAsync(harness, Password, "add", "erika", "--admin", "--language", "de")).Code);
        Assert.Equal(0, (await RunAsync(harness, Password, "add", "otto", "--admin", "--language", "en")).Code);

        await using var db = harness.Database();
        Assert.Equal("de", (await db.Accounts.SingleAsync(account => account.Username == "erika", Ct)).Language);
        Assert.Equal(DefaultTags.For("de").Select(tag => tag.Name).ToHashSet(),
            await db.Set<DocumentTag>().Select(tag => tag.Name).ToHashSetAsync(Ct));
    }

    [Theory]
    [InlineData("lange-passphrase-1\nandere-passphrase-2\n", "The passwords differ")]
    [InlineData("kurz\nkurz\n", "at least 12 characters")]
    public async Task Add_refuses_differing_or_weak_passwords(string input, string message)
    {
        await using var harness = new JobHarness();

        var (code, output) = await RunAsync(harness, input, "add", "erika");

        Assert.Equal(1, code);
        Assert.Contains(message, output, StringComparison.Ordinal);
        Assert.False(await harness.Accounts.AnyAsync(Ct));
    }

    [Fact]
    public async Task Set_password_resets_a_lost_password()
    {
        await using var harness = new JobHarness();
        await harness.Accounts.CreateAsync("erika", null, "vergessen-123", isAdmin: true, actorId: null, Ct);

        var (code, _) = await RunAsync(harness, "neue-passphrase-22\nneue-passphrase-22\n", "set-password", "ERIKA");

        Assert.Equal(0, code);
        Assert.Null(await harness.Accounts.VerifyAsync("erika", "vergessen-123", Ct));
        Assert.NotNull(await harness.Accounts.VerifyAsync("erika", "neue-passphrase-22", Ct));
    }

    [Fact]
    public async Task List_shows_names_and_flags_but_no_secrets()
    {
        await using var harness = new JobHarness();
        await harness.Accounts.CreateAsync("erika", "Erika Muster", "lange-passphrase-1", isAdmin: true, actorId: null, Ct);

        var (code, output) = await RunAsync(harness, "", "list");

        Assert.Equal(0, code);
        Assert.Contains("erika\tErika Muster\t(admin)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("AQAAAA", output, StringComparison.Ordinal); // The start of an Identity v3 hash.
    }

    [Theory]
    [InlineData]
    [InlineData("remove", "erika")]
    [InlineData("add", "erika", "geheim-als-argument")]
    public async Task Unknown_commands_and_passwords_as_arguments_show_the_usage(params string[] args)
    {
        await using var harness = new JobHarness();

        var (code, output) = await RunAsync(harness, "", args);

        Assert.Equal(2, code);
        Assert.Contains("Usage:", output, StringComparison.Ordinal);
        Assert.False(await harness.Accounts.AnyAsync(Ct));
    }
}
