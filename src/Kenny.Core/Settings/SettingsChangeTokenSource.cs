using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Kenny.Core.Settings;

/// <summary>Makes <see cref="IOptionsMonitor{TOptions}"/> rebuild the named options of <typeparamref name="TOptions"/> after a save.</summary>
public sealed class SettingsChangeTokenSource<TOptions>(SettingsStore store, string? name = null) : IOptionsChangeTokenSource<TOptions>
{
    public string Name { get; } = name ?? Options.DefaultName;

    public IChangeToken GetChangeToken() => store.GetChangeToken();
}
