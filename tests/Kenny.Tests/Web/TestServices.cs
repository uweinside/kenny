using System.Globalization;
using System.Resources;
using Kenny.Core.Maintenance;
using Kenny.Web;
using Kenny.Web.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;

namespace Kenny.Tests.Web;

public static class TestServices
{
    public static IServiceCollection AddKennyLocalization(this IServiceCollection services)
    {
        services.AddSingleton<IStringLocalizer<Messages>, EnglishMessagesLocalizer>();
        services.AddSingleton<Messages>();
        services.TryAddSingleton<OperationGate>();
        services.TryAddSingleton<ResetNotifications>();
        services.TryAddScoped<ResetCircuit>();
        return services;
    }

    sealed class EnglishMessagesLocalizer : IStringLocalizer<Messages>
    {
        readonly ResourceManager _resources = new("Kenny.Web.Resources.Messages", typeof(Messages).Assembly);

        public LocalizedString this[string name] => this[name, []];

        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                var resource = _resources.GetString(name, CultureInfo.InvariantCulture);
                var value = resource ?? name;
                var formatted = arguments.Length == 0 ? value : string.Format(CultureInfo.InvariantCulture, value, arguments);
                return new LocalizedString(name, formatted, resourceNotFound: resource is null);
            }
        }

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures)
        {
            var set = _resources.GetResourceSet(CultureInfo.InvariantCulture, true, includeParentCultures);
            return set is null
                ? []
                : set.Cast<System.Collections.DictionaryEntry>()
                    .Select(entry => new LocalizedString(entry.Key?.ToString() ?? "", entry.Value?.ToString() ?? ""));
        }
    }
}
