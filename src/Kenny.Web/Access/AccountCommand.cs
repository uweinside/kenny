using System.Text;
using Kenny.Core.Access;

namespace Kenny.Web.Access;

/// <summary>
/// <c>kenny accounts …</c>: creates the first account and resets a lost password from the command line, in the container
/// (decision 25, docs/design.md "Sign-in and access"). Only someone who can run commands in the container can use it,
/// so it needs no sign-in. Passwords are read without echo from a terminal, or one line each from redirected input;
/// they are never accepted as arguments, which would leave them in the shell history and the process list.
/// </summary>
public sealed class AccountCommand(AccountService accounts, TextReader input, TextWriter output, bool interactive)
{
    public const string Name = "accounts";

    const string Usage = """
        Usage:
          kenny accounts add <username> [--admin] [--name "Display name"] [--language en|de]
          kenny accounts set-password <username>
          kenny accounts list
        Passwords are asked for, never given as arguments. The language of the first admin is also that of the default tags.
        """;

    /// <summary>Runs the command after <c>accounts</c>; returns the exit code (0 done, 1 refused, 2 usage).</summary>
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        switch (args)
        {
            case ["list"]:
                return await ListAsync(cancellationToken).ConfigureAwait(false);
            case ["set-password", var username]:
                return await SetPasswordAsync(username, cancellationToken).ConfigureAwait(false);
            case ["add", var username, .. var rest] when ParseAdd(rest) is { } add:
                return await AddAsync(username, add.Name, add.Admin, add.Language, cancellationToken).ConfigureAwait(false);
            default:
                await output.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }
    }

    static (bool Admin, string? Name, string Language)? ParseAdd(string[] rest)
    {
        var admin = false;
        string? name = null;
        var language = UiLanguage.English;
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--admin":
                    admin = true;
                    break;
                case "--name" when i + 1 < rest.Length:
                    name = rest[++i];
                    break;
                case "--language" when i + 1 < rest.Length && UiLanguage.IsSupported(rest[i + 1]):
                    language = rest[++i];
                    break;
                default:
                    return null;
            }
        }
        return (admin, name, language);
    }

    async Task<int> AddAsync(string username, string? name, bool admin, string language, CancellationToken cancellationToken)
    {
        if (await NewPasswordAsync(username).ConfigureAwait(false) is not { } password)
            return 1;
        var result = await accounts.CreateAsync(username, name, password, admin, actorId: null, language, cancellationToken).ConfigureAwait(false);
        if (result.Account is not { } account)
            return await RefusedAsync(result.Problem).ConfigureAwait(false);
        await output.WriteLineAsync($"Account {account.Username} created{(account.IsAdmin ? " (admin)" : "")}.").ConfigureAwait(false);
        return 0;
    }

    async Task<int> SetPasswordAsync(string username, CancellationToken cancellationToken)
    {
        if (await accounts.FindIdAsync(username, cancellationToken).ConfigureAwait(false) is not { } id)
            return await RefusedAsync(AccountProblem.NotFound).ConfigureAwait(false);
        if (await NewPasswordAsync(username).ConfigureAwait(false) is not { } password)
            return 1;
        var result = await accounts.ResetPasswordAsync(id, password, actorId: null, cancellationToken).ConfigureAwait(false);
        if (result.Account is not { } account)
            return await RefusedAsync(result.Problem).ConfigureAwait(false);
        await output.WriteLineAsync($"Password of {account.Username} changed; its sessions have ended.").ConfigureAwait(false);
        return 0;
    }

    async Task<int> ListAsync(CancellationToken cancellationToken)
    {
        var all = await accounts.ListAsync(cancellationToken).ConfigureAwait(false);
        if (all.Count == 0)
            await output.WriteLineAsync("No accounts yet. Create one with: kenny accounts add <username> --admin").ConfigureAwait(false);
        foreach (var account in all)
        {
            var flags = string.Join(", ", new[] { account.IsAdmin ? "admin" : null, account.Disabled ? "disabled" : null }.OfType<string>());
            await output.WriteLineAsync($"{account.Username}\t{account.DisplayName}{(flags.Length > 0 ? $"\t({flags})" : "")}").ConfigureAwait(false);
        }
        return 0;
    }

    async Task<string?> NewPasswordAsync(string username)
    {
        var password = await ReadSecretAsync("Password: ").ConfigureAwait(false);
        var repeat = await ReadSecretAsync("Repeat:   ").ConfigureAwait(false);
        if (password is null || repeat is null || !string.Equals(password, repeat, StringComparison.Ordinal))
        {
            await output.WriteLineAsync("The passwords differ; nothing changed.").ConfigureAwait(false);
            return null;
        }
        if (AccountService.CheckPassword(password, username) is { } weak)
        {
            await RefusedAsync(weak).ConfigureAwait(false);
            return null;
        }
        return password;
    }

    async Task<string?> ReadSecretAsync(string prompt)
    {
        await output.WriteAsync(prompt).ConfigureAwait(false);
        if (!interactive)
        {
            var line = await input.ReadLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            return line;
        }
        var secret = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0)
                    secret.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
                secret.Append(key.KeyChar);
        }
        await output.WriteLineAsync().ConfigureAwait(false);
        return secret.ToString();
    }

    async Task<int> RefusedAsync(AccountProblem? problem)
    {
        await output.WriteLineAsync(Messages.ForCommand(problem)).ConfigureAwait(false);
        return 1;
    }
}
