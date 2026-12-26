using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kenny.Core.Rules;

/// <summary>
/// The domain context in OmNom's <c>context.json</c> format: own names, people, households, properties,
/// vehicles, correspondent rules, custom fields and the title scheme. The real file is private. OmNom's tag rules
/// (<c>tagregeln</c>) are optional here: Kenny reads them only to seed its own tag definitions on the first import
/// (docs/design.md, "Tags") and otherwise keeps the key unchanged for OmNom.
/// Three optional keys are kenny's own and replace special cases that OmNom has in code
/// (docs/design.md, "Local checks"): <c>fahrzeuge.*.stichworte</c>, <c>fahrzeugkonflikte</c> and
/// <c>korrespondenten.schreibweisen</c>.
/// </summary>
public sealed class ArchiveContext
{
    static readonly string[] RequiredKeys =
    [
        "eigene_namen", "personen", "haushalte", "gemeinschaften", "immobilien", "fahrzeuge",
        "korrespondenten", "zielbetrieb", "zusatzfelder",
        "personenregel", "immobilienregel", "fahrzeugregel",
    ];

    ArchiveContext(JsonObject raw)
    {
        Raw = raw;
        OwnNames = Strings(raw["eigene_namen"]);
        Persons = Object(raw, "personen").Select(p => p.Key).ToList();
        Households = Object(raw, "haushalte").Select(p => new Household(p.Key, Strings(p.Value))).ToList();
        Communities = Object(raw, "gemeinschaften").Select(p => p.Key).ToList();
        Properties = Object(raw, "immobilien").Select(p => Property(p.Key, p.Value as JsonObject)).ToList();
        Vehicles = Object(raw, "fahrzeuge").Select(p => Vehicle(p.Key, p.Value as JsonObject)).ToList();

        var correspondents = raw["korrespondenten"] as JsonObject ?? throw Missing("korrespondenten");
        CorrespondentRule = correspondents["regel"]?.DeepClone();
        BankHints = (correspondents["bankhinweise"] as JsonObject ?? [])
            .Select(p => new BankHint(p.Key, Strings(p.Value))).ToList();
        CorrespondentSpellings = (correspondents["schreibweisen"] as JsonObject ?? [])
            .Select(p => new Spelling(p.Key, (string?)p.Value ?? "")).Where(s => s.Canonical.Length > 0).ToList();

        TitleScheme = (raw["zielbetrieb"] as JsonObject)?["titel"]?.DeepClone();
        TagRules = (JsonObject?)raw["tagregeln"]?.DeepClone() ?? [];

        // OmNom adds these two fields after loading the context.
        var fields = (JsonObject)raw["zusatzfelder"]!.DeepClone();
        fields["Zahlungsbetrag"] = "Geldbetrag";
        fields["Ablesefrist"] = "Datum";
        CustomFieldsJson = fields;
        CustomFields = fields.Select(p => new CustomFieldRule(p.Key, p.Value?.ToString() ?? "")).ToList();

        VehicleConflicts = (raw["fahrzeugkonflikte"] as JsonArray ?? [])
            .Select(Strings).Where(pair => pair.Count >= 2).ToList();
    }

    /// <summary>The parsed file, unchanged.</summary>
    public JsonObject Raw { get; }

    public IReadOnlyList<string> OwnNames { get; }
    public IReadOnlyList<string> Persons { get; }
    public IReadOnlyList<Household> Households { get; }
    public IReadOnlyList<string> Communities { get; }
    public IReadOnlyList<PropertyInfo> Properties { get; }
    public IReadOnlyList<VehicleInfo> Vehicles { get; }
    public IReadOnlyList<BankHint> BankHints { get; }
    public IReadOnlyList<Spelling> CorrespondentSpellings { get; }
    public IReadOnlyList<IReadOnlyList<string>> VehicleConflicts { get; }
    public IReadOnlyList<CustomFieldRule> CustomFields { get; }

    public JsonNode? CorrespondentRule { get; }
    public JsonNode? TitleScheme { get; }
    /// <summary>OmNom's <c>tagregeln</c>, tag name to rule text; empty without the key.</summary>
    public JsonObject TagRules { get; }

    /// <summary>Custom field definitions including the two OmNom adds (<c>Zahlungsbetrag</c>, <c>Ablesefrist</c>).</summary>
    public JsonObject CustomFieldsJson { get; }

    public string? CustomFieldKind(string name) => CustomFields.FirstOrDefault(f => f.Name == name)?.Kind;

    public bool HasCustomField(string name) => CustomFields.Any(f => f.Name == name);

    /// <summary>
    /// Parses and checks a context file. A <see cref="FormatException"/> names every key that is missing or has the
    /// wrong type (docs/scan-app-handover.md, "The context file"), never a value: the file is private.
    /// </summary>
    public static ArchiveContext Parse(string json)
    {
        var raw = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("context.json must be a JSON object.");
        var problems = Problems(raw);
        if (problems.Count > 0)
            throw new FormatException("context.json: " + string.Join("; ", problems));
        return new ArchiveContext(raw);
    }

    /// <summary>The keys of <paramref name="raw"/> that are missing or have the wrong type, as messages without values.</summary>
    public static IReadOnlyList<string> Problems(JsonObject raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var problems = new List<string>();
        var missing = RequiredKeys.Where(k => raw[k] is null).ToList();
        if (missing.Count > 0)
            problems.Add("missing keys: " + string.Join(", ", missing));

        void Check(string key, JsonNode? node, Func<JsonNode, bool> ok, string expected)
        {
            if (node is not null && !ok(node))
                problems.Add($"'{key}' must be {expected}");
        }

        Check("eigene_namen", raw["eigene_namen"], IsStringList, "a list of strings");
        foreach (var key in new[] { "personenregel", "immobilienregel", "fahrzeugregel" })
            Check(key, raw[key], IsString, "a string");
        Check("personen", raw["personen"], n => IsMap(n, IsString), "an object of strings");
        Check("haushalte", raw["haushalte"], n => IsMap(n, IsStringList), "an object of string lists");
        // The handover describes a description per community, OmNom's tests use a member list, the owner's file an object;
        // OmNom reads only the names, so any value is accepted.
        Check("gemeinschaften", raw["gemeinschaften"], n => n is JsonObject, "an object");
        Check("immobilien", raw["immobilien"], n => IsMap(n, v => v is JsonObject), "an object of objects");
        Check("fahrzeuge", raw["fahrzeuge"], n => IsMap(n, v => v is JsonObject), "an object of objects");
        Check("tagregeln", raw["tagregeln"], n => IsMap(n, IsString), "an object of strings");
        Check("zusatzfelder", raw["zusatzfelder"], n => IsMap(n, IsString), "an object of strings");

        if (raw["korrespondenten"] is { } correspondents)
        {
            if (correspondents is JsonObject c)
            {
                if (c["regel"] is null)
                    problems.Add("missing key: korrespondenten.regel");
                Check("korrespondenten.regel", c["regel"], IsString, "a string");
                if (c["bankhinweise"] is null)
                    problems.Add("missing key: korrespondenten.bankhinweise");
                Check("korrespondenten.bankhinweise", c["bankhinweise"], n => IsMap(n, IsStringList), "an object of string lists");
            }
            else
            {
                problems.Add("'korrespondenten' must be an object");
            }
        }

        if (raw["zielbetrieb"] is { } target)
        {
            if (target is JsonObject t)
            {
                if (t["titel"] is null)
                    problems.Add("missing key: zielbetrieb.titel");
                // A text or, as in the owner's file, an object (schema, example, rule); it goes to the model unchanged, as in OmNom.
                Check("zielbetrieb.titel", t["titel"], n => IsString(n) || n is JsonObject, "a string or an object");
            }
            else
            {
                problems.Add("'zielbetrieb' must be an object");
            }
        }
        return problems;
    }

    static bool IsString(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String;

    static bool IsStringList(JsonNode? node) => node is JsonArray array && array.All(IsString);

    static bool IsMap(JsonNode node, Func<JsonNode?, bool> value) => node is JsonObject obj && obj.All(p => value(p.Value));

    public static ArchiveContext Load(string path) => Parse(File.ReadAllText(path));

    static FormatException Missing(string key) => new($"context.json: '{key}' must be an object.");

    static JsonObject Object(JsonObject raw, string key) => raw[key] as JsonObject ?? throw Missing(key);

    static List<string> Strings(JsonNode? node) => node switch
    {
        JsonArray array => array.Select(n => n?.GetValueKind() == JsonValueKind.String ? (string)n! : null).OfType<string>().ToList(),
        JsonObject obj => obj.Select(p => p.Value?.GetValueKind() == JsonValueKind.String ? (string)p.Value! : null).OfType<string>().ToList(),
        _ => [],
    };

    static PropertyInfo Property(string name, JsonObject? obj)
    {
        obj ??= [];
        // OmNom: obj.get('eigentuemer', obj.get('rolle')); a present null stays null.
        var assignment = obj.ContainsKey("eigentuemer") ? obj["eigentuemer"] : obj["rolle"];
        return new PropertyInfo(name, (string?)obj["adresse"] ?? "", Strings(obj["mieter"]), Strings(obj["frueher"]), assignment?.DeepClone());
    }

    static VehicleInfo Vehicle(string name, JsonObject? obj)
    {
        obj ??= [];
        return new VehicleInfo(name, obj["modell"]?.ToString() ?? "", (string?)obj["kennzeichen"], Strings(obj["stichworte"]));
    }
}

public sealed record Household(string Name, IReadOnlyList<string> Members);

/// <summary>A property; <c>Assignment</c> is the owner (<c>eigentuemer</c>) or role (<c>rolle</c>) as given in the file.</summary>
public sealed record PropertyInfo(string Name, string Address, IReadOnlyList<string> Tenants, IReadOnlyList<string> FormerTenants, JsonNode? Assignment);

/// <summary>A vehicle; <c>Keywords</c> (kenny: <c>stichworte</c>) are words that also point to it.</summary>
public sealed record VehicleInfo(string Name, string Model, string? Plate, IReadOnlyList<string> Keywords);

public sealed record BankHint(string Bank, IReadOnlyList<string> Aliases);

/// <summary>kenny: a correspondent name starting with <see cref="Prefix"/> is written as <see cref="Canonical"/>.</summary>
public sealed record Spelling(string Prefix, string Canonical);

public sealed record CustomFieldRule(string Name, string Kind);
