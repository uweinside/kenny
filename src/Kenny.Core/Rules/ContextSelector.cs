using System.Text.Json.Nodes;

namespace Kenny.Core.Rules;

/// <summary>Picks the parts of the context that concern one document, from its OCR text (OmNom <c>context</c>).</summary>
public static class ContextSelector
{
    const string HouseholdHint = "Direkt betroffene Person zusammen mit dem passenden Haushalt als getrennte Tags. Bei Immobilien nur explizit beteiligte Gemeinschaft markieren.";

    public static JsonObject Select(ArchiveContext context, string ocrText)
    {
        ArgumentNullException.ThrowIfNull(context);
        var t = Text.Norm(ocrText);
        var flatText = Text.Flat(t);
        bool Hit(string x) => Text.IsMatch(t, @"(?<!\w)" + Text.Escape(Text.Norm(x)) + @"(?!\w)");

        var ctx = new JsonObject { ["haushaltshinweis"] = HouseholdHint };
        foreach (var group in new[] { "personenregel", "immobilienregel", "fahrzeugregel" })
            ctx[group] = context.Raw[group]?.DeepClone();

        ctx["eigene Seite"] = new JsonArray([.. context.OwnNames.Where(Hit).Select(n => (JsonNode?)n)]);

        foreach (var person in context.Persons.Where(Hit))
        {
            var household = context.Households.FirstOrDefault(h => h.Members.Contains(person))?.Name ?? "ohne Haushaltstag";
            ctx[person] = "Person, Haushalt " + household;
        }

        foreach (var property in context.Properties)
        {
            var tenants = property.Tenants.Concat(property.FormerTenants)
                .Where(v => Text.Clean(v).Length > 0 && Hit(Text.Clean(v).Split(' ')[^1]))
                .ToList();
            // OmNom splits the address into street and city at ", ".
            var parts = property.Address.Split(", ");
            var (street, city) = parts.Length == 2 ? (parts[0], parts[1]) : (property.Address, null);
            if ((city is not null && Hit(city)) || tenants.Count > 0 || flatText.Contains(Text.Flat(street), StringComparison.Ordinal))
            {
                ctx[property.Name] = new JsonObject
                {
                    ["Mieter im Text"] = new JsonArray([.. tenants.Select(v => (JsonNode?)v)]),
                    ["Zuordnung heute"] = property.Assignment?.DeepClone(),
                };
            }
        }

        foreach (var vehicle in context.Vehicles)
        {
            var plateFound = !string.IsNullOrEmpty(vehicle.Plate) && flatText.Contains(Text.Flat(vehicle.Plate), StringComparison.Ordinal);
            // kenny: keywords replace OmNom's hard-coded model word for two of the owner's vehicles.
            var keyword = vehicle.Keywords.Any(k => t.Contains(Text.Norm(k), StringComparison.Ordinal));
            if (plateFound || Hit(vehicle.Name) || keyword)
                ctx[vehicle.Name] = vehicle.Model + (plateFound ? " Kennzeichen erkannt" : "");
        }

        foreach (var bank in context.BankHints)
        {
            if (bank.Aliases.Prepend(bank.Bank).Any(Hit))
                ctx[bank.Bank] = "Bankhinweis, Aussteller prüfen";
        }
        return ctx;
    }
}
