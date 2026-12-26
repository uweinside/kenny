using Kenny.Core.Access;
using Kenny.Tests.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Tests.Access;

public sealed class AccountServiceTests
{
    const string Password = "lange-passphrase-1";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(JobHarness Harness, SignedInUser Admin, SignedInUser Erika)> SetUpAsync()
    {
        var harness = new JobHarness();
        var admin = await harness.Accounts.CreateAsync("admin", "Admin", "admin-passphrase-1", isAdmin: true, actorId: null, Ct);
        var erika = await harness.Accounts.CreateAsync("erika", "Erika Muster", Password, isAdmin: false, admin.Account!.Id, Ct); // Just created.
        return (harness, admin.Account, erika.Account!);
    }

    [Fact]
    public async Task Password_is_stored_only_as_a_salted_hash()
    {
        var (harness, _, erika) = await SetUpAsync();
        await using var _ = harness;
        await harness.Accounts.CreateAsync("max", null, Password, isAdmin: false, actorId: null, Ct);

        await using var db = harness.Database();
        var hashes = await db.Accounts.Where(a => a.Username != "admin").Select(a => a.PasswordHash).ToListAsync(Ct);

        Assert.All(hashes, h => Assert.DoesNotContain(Password, h, StringComparison.Ordinal));
        // The same password gives different hashes: each has its own salt.
        Assert.Equal(2, hashes.Distinct().Count());
        Assert.Equal("erika", (await harness.Accounts.VerifyAsync("erika", Password, Ct))?.Username);
        Assert.Equal(erika.Id, (await harness.Accounts.VerifyAsync("erika", Password, Ct))?.Id);
    }

    [Theory]
    [InlineData("", AccountProblem.UsernameInvalid)]
    [InlineData("mit leerzeichen", AccountProblem.UsernameInvalid)]
    [InlineData("ERIKA", AccountProblem.UsernameTaken)]
    public async Task Username_must_be_valid_and_unique_ignoring_case(string username, AccountProblem expected)
    {
        var (harness, _, _) = await SetUpAsync();
        await using var _ = harness;

        var result = await harness.Accounts.CreateAsync(username, null, Password, isAdmin: false, actorId: null, Ct);

        Assert.Equal(expected, result.Problem);
    }

    [Theory]
    [InlineData("kurz", AccountProblem.PasswordTooShort)]
    [InlineData("max.mustermann", AccountProblem.PasswordIsUsername)]
    public async Task Weak_passwords_are_refused(string password, AccountProblem expected)
    {
        await using var harness = new JobHarness();

        var result = await harness.Accounts.CreateAsync("max.mustermann", null, password, isAdmin: false, actorId: null, Ct);

        Assert.Equal(expected, result.Problem);
        Assert.False(await harness.Accounts.AnyAsync(Ct));
    }

    [Fact]
    public async Task Changing_ones_password_needs_the_current_one_and_ends_other_sessions()
    {
        var (harness, _, erika) = await SetUpAsync();
        await using var _ = harness;

        var wrong = await harness.Accounts.ChangeOwnPasswordAsync(erika.Id, "nicht-das-alte-1", "neue-passphrase-22", Ct);
        var changed = await harness.Accounts.ChangeOwnPasswordAsync(erika.Id, Password, "neue-passphrase-22", Ct);

        Assert.Equal(AccountProblem.WrongPassword, wrong.Problem);
        Assert.True(changed.Succeeded);
        Assert.Null(await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct));
        Assert.NotNull(await harness.Accounts.CurrentAsync(erika.Id, changed.Account!.SecurityStamp, Ct)); // Succeeded.
        Assert.Null(await harness.Accounts.VerifyAsync("erika", Password, Ct));
        Assert.NotNull(await harness.Accounts.VerifyAsync("erika", "neue-passphrase-22", Ct));
    }

    [Fact]
    public async Task Disabling_an_account_ends_its_sessions_and_enabling_lets_it_sign_in_again()
    {
        var (harness, admin, erika) = await SetUpAsync();
        await using var _ = harness;

        await harness.Accounts.SetDisabledAsync(erika.Id, disabled: true, admin.Id, Ct);
        Assert.Null(await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct));
        Assert.Null(await harness.Accounts.VerifyAsync("erika", Password, Ct));

        await harness.Accounts.SetDisabledAsync(erika.Id, disabled: false, admin.Id, Ct);
        Assert.NotNull(await harness.Accounts.VerifyAsync("erika", Password, Ct));
    }

    [Fact]
    public async Task Display_name_change_keeps_the_session()
    {
        var (harness, _, erika) = await SetUpAsync();
        await using var _ = harness;

        var result = await harness.Accounts.SetDisplayNameAsync(erika.Id, "Erika M.", Ct);

        Assert.Equal("Erika M.", (await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct))?.DisplayName);
        Assert.Equal(erika.SecurityStamp, result.Account?.SecurityStamp);
    }

    [Fact]
    public async Task Language_is_saved_per_account_without_ending_the_session()
    {
        var (harness, _, erika) = await SetUpAsync();
        await using var _ = harness;

        var result = await harness.Accounts.SetLanguageAsync(erika.Id, UiLanguage.German, Ct);

        Assert.True(result.Succeeded);
        Assert.Equal(UiLanguage.German, result.Account?.Language);
        Assert.Equal(UiLanguage.German, (await harness.Accounts.VerifyAsync("erika", Password, Ct))?.Language);
        Assert.Equal(UiLanguage.German, (await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct))?.Language);
        Assert.Equal(erika.SecurityStamp, result.Account?.SecurityStamp);
    }

    [Fact]
    public async Task Unsupported_language_is_refused()
    {
        var (harness, _, erika) = await SetUpAsync();
        await using var _ = harness;

        var result = await harness.Accounts.SetLanguageAsync(erika.Id, "fr", Ct);

        Assert.Equal(AccountProblem.LanguageInvalid, result.Problem);
        Assert.Equal(UiLanguage.English, (await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct))?.Language);
    }

    [Fact]
    public async Task Only_admins_manage_accounts()
    {
        var (harness, admin, erika) = await SetUpAsync();
        await using var _ = harness;

        Assert.Equal(AccountProblem.NotAdmin, (await harness.Accounts.CreateAsync("max", null, Password, isAdmin: true, erika.Id, Ct)).Problem);
        Assert.Equal(AccountProblem.NotAdmin, (await harness.Accounts.ResetPasswordAsync(admin.Id, "uebernommen-123", erika.Id, Ct)).Problem);
        Assert.Equal(AccountProblem.NotAdmin, (await harness.Accounts.SetAdminAsync(admin.Id, isAdmin: false, erika.Id, Ct)).Problem);
        Assert.Equal(AccountProblem.NotAdmin, (await harness.Accounts.SetDisabledAsync(admin.Id, disabled: true, erika.Id, Ct)).Problem);
        Assert.NotNull(await harness.Accounts.VerifyAsync("admin", "admin-passphrase-1", Ct));
    }

    [Fact]
    public async Task Admin_cannot_disable_or_demote_themselves_so_the_last_admin_stays()
    {
        var (harness, admin, _) = await SetUpAsync();
        await using var _ = harness;

        Assert.Equal(AccountProblem.OwnAccount, (await harness.Accounts.SetDisabledAsync(admin.Id, disabled: true, admin.Id, Ct)).Problem);
        Assert.Equal(AccountProblem.OwnAccount, (await harness.Accounts.SetAdminAsync(admin.Id, isAdmin: false, admin.Id, Ct)).Problem);
        Assert.True((await harness.Accounts.CurrentAsync(admin.Id, admin.SecurityStamp, Ct))?.IsAdmin);
    }

    [Fact]
    public async Task Admin_role_change_ends_the_sessions_so_the_new_role_applies()
    {
        var (harness, admin, erika) = await SetUpAsync();
        await using var _ = harness;

        var promoted = await harness.Accounts.SetAdminAsync(erika.Id, isAdmin: true, admin.Id, Ct);

        Assert.Null(await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct));
        Assert.True(promoted.Account?.IsAdmin);
    }

    [Fact]
    public async Task Reset_by_an_admin_needs_no_old_password_and_ends_the_sessions()
    {
        var (harness, admin, erika) = await SetUpAsync();
        await using var _ = harness;

        var reset = await harness.Accounts.ResetPasswordAsync(erika.Id, "vom-admin-gesetzt-1", admin.Id, Ct);

        Assert.True(reset.Succeeded);
        Assert.Null(await harness.Accounts.CurrentAsync(erika.Id, erika.SecurityStamp, Ct));
        Assert.NotNull(await harness.Accounts.VerifyAsync("erika", "vom-admin-gesetzt-1", Ct));
    }

    [Fact]
    public async Task Sign_in_records_the_time()
    {
        var (harness, _, _) = await SetUpAsync();
        await using var _ = harness;

        await harness.Accounts.VerifyAsync("erika", Password, Ct);

        Assert.NotNull((await harness.Accounts.ListAsync(Ct)).Single(a => a.Username == "erika").LastSignIn);
        Assert.Null((await harness.Accounts.ListAsync(Ct)).Single(a => a.Username == "admin").LastSignIn);
    }
}
