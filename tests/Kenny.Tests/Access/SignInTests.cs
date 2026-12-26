using Kenny.Core.Access;
using Kenny.Tests.Jobs;

namespace Kenny.Tests.Access;

public sealed class SignInTests
{
    const string Client = "192.0.2.10";
    const string Password = "lange-passphrase-1";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<JobHarness> HarnessAsync()
    {
        var harness = new JobHarness();
        await harness.Accounts.CreateAsync("erika", "Erika Muster", Password, isAdmin: false, actorId: null, Ct);
        return harness;
    }

    [Fact]
    public async Task Account_signs_in_with_id_display_name_and_stamp()
    {
        await using var harness = await HarnessAsync();

        var result = await harness.SignIn.SignInAsync("erika", Password, Client, Ct);

        Assert.Equal(SignInOutcome.SignedIn, result.Outcome);
        Assert.Equal("erika", result.User?.Username);
        Assert.Equal("Erika Muster", result.User?.DisplayName);
        Assert.False(result.User?.IsAdmin);
        Assert.False(string.IsNullOrEmpty(result.User?.SecurityStamp));
    }

    [Fact]
    public async Task Username_is_matched_ignoring_case_and_surrounding_spaces()
    {
        await using var harness = await HarnessAsync();

        var result = await harness.SignIn.SignInAsync("  ERIKA ", Password, Client, Ct);

        Assert.Equal(SignInOutcome.SignedIn, result.Outcome);
        Assert.Equal("erika", result.User?.Username);
    }

    [Theory]
    [InlineData("erika", "falsch-aber-lang")]
    [InlineData("niemand", Password)]
    public async Task Wrong_password_and_unknown_user_get_the_same_answer(string username, string password)
    {
        await using var harness = await HarnessAsync();

        var result = await harness.SignIn.SignInAsync(username, password, Client, Ct);

        Assert.Equal(SignInOutcome.WrongCredentials, result.Outcome);
        Assert.Null(result.User);
    }

    [Fact]
    public async Task Disabled_account_cannot_sign_in()
    {
        await using var harness = await HarnessAsync();
        var admin = await harness.Accounts.CreateAsync("admin", null, "admin-passphrase-1", isAdmin: true, actorId: null, Ct);
        var erika = await harness.Accounts.FindIdAsync("erika", Ct);
        await harness.Accounts.SetDisabledAsync(erika!.Value, disabled: true, admin.Account!.Id, Ct); // Both were just created.

        var result = await harness.SignIn.SignInAsync("erika", Password, Client, Ct);

        Assert.Equal(SignInOutcome.WrongCredentials, result.Outcome);
    }

    [Fact]
    public async Task Empty_password_is_refused_as_incomplete()
    {
        await using var harness = await HarnessAsync();

        var result = await harness.SignIn.SignInAsync("erika", "", Client, Ct);

        Assert.Equal(SignInOutcome.Incomplete, result.Outcome);
    }

    [Fact]
    public async Task Five_wrong_passwords_block_even_the_right_one()
    {
        await using var harness = await HarnessAsync();
        for (var i = 0; i < SignInThrottle.UserLimit; i++)
            await harness.SignIn.SignInAsync("erika", "falsch-aber-lang", Client, Ct);

        var result = await harness.SignIn.SignInAsync("erika", Password, Client, Ct);

        Assert.Equal(SignInOutcome.TooManyAttempts, result.Outcome);
    }

    [Fact]
    public async Task Kenny_never_asks_paperless_to_sign_someone_in()
    {
        await using var harness = await HarnessAsync();

        await harness.SignIn.SignInAsync("erika", Password, Client, Ct);
        await harness.SignIn.SignInAsync("erika", "falsch-aber-lang", Client, Ct);

        Assert.Empty(harness.Paperless.Requests);
    }
}
