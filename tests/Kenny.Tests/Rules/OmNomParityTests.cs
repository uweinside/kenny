using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core.Ai;
using Kenny.Core.Rules;
using Kenny.Core.Tags;

namespace Kenny.Tests.Rules;

/// <summary>
/// The C# rules must give the same results as OmNom's functions on the cases in Parity/cases.json.
/// The expected results come from tools/omnom-parity/generate.py, which runs OmNom's own code.
/// Results are rendered in OmNom's form (German labels) only here, for the comparison.
/// </summary>
public sealed class OmNomParityTests
{
    static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Rules", "Parity");
    static readonly JsonObject Expected = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "expected.json")))!;
    static readonly ArchiveContext Context = ArchiveContext.Load(Path.Combine(Folder, "context.json"));
    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // OmNom as tag definitions (decision 28): its tag rules, and its fixed list of tax and status tags as manual ones.
    static readonly TagCatalog Tags = new(
        Context.TagRules.Select(rule => new TagDefinition(rule.Key) { Rule = (string)rule.Value! }) // the fixture's rules are strings
            .Concat(new[] { "Steuer JJJJ", "Steuerrelevant", "Bezahlt", "ToDo" }
                .Select(name => new TagDefinition(name) { Mode = TagMode.Manual })));

    [Theory]
    [InlineData("context")]
    [InlineData("evidence")]
    [InlineData("date_matches")]
    [InlineData("period_matches")]
    [InlineData("customer_label_nearby")]
    [InlineData("name_in_text")]
    [InlineData("company")]
    [InlineData("match_partners")]
    [InlineData("without_party")]
    [InlineData("amount")]
    [InlineData("field_value")]
    [InlineData("unread")]
    [InlineData("review")]
    [InlineData("request")]
    public void Matches_OmNom(string group)
    {
        var cases = Expected[group]!.AsArray();
        Assert.NotEmpty(cases);
        var failures = new List<string>();
        foreach (var c in cases.Select(n => n!.AsObject()))
        {
            var expectedNode = c["expected"]!.DeepClone();
            // Deliberate difference: a new scan has no previous title, so kenny leaves OmNom's empty "Titel bisher" out.
            if (group == "request" && (string?)expectedNode["user"]?["Titel bisher"] == "")
                expectedNode["user"]!.AsObject().Remove("Titel bisher");
            if (group == "request")
                expectedNode["rules"]!["tags"] = new JsonObject();
            var expected = expectedNode.ToJsonString(Json);
            var actual = Run(group, c).ToJsonString(Json);
            if (group == "match_partners")
                (expected, actual) = (Sorted(expected), Sorted(actual));
            if (expected != actual)
                failures.Add($"{Describe(c)}\n  expected {expected}\n  actual   {actual}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {cases.Count} cases differ from OmNom:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void Every_group_in_the_fixture_is_tested()
    {
        var tested = typeof(OmNomParityTests).GetMethod(nameof(Matches_OmNom))!
            .GetCustomAttributes(typeof(InlineDataAttribute), false).Cast<InlineDataAttribute>()
            .Select(a => (string)a.Data[0]!).ToHashSet();
        var groups = Expected.Select(p => p.Key).Where(k => !k.StartsWith('_'));
        Assert.Empty(groups.Except(tested));
    }

    static JsonNode Run(string group, JsonObject c)
    {
        string S(string key) => (string)c[key]!;
        DateOnly D(string key) => DateOnly.Parse(S(key), System.Globalization.CultureInfo.InvariantCulture);
        return group switch
        {
            "context" => ContextSelector.Select(Context, S("text")),
            "evidence" => Grade(Evidence.Grade(S("quote"), S("text"))),
            "date_matches" => JsonValue.Create(Dates.Matches(D("date"), S("quote"))),
            "period_matches" => Period(Dates.MatchesPeriod(D("date"), S("quote"), (bool)c["end"]!)),
            "customer_label_nearby" => JsonValue.Create(Reviewer.CustomerLabelNearby(S("value"), S("text"))),
            "name_in_text" => JsonValue.Create(Partners.NameInText(S("name"), S("text"))),
            "company" => CompanyNode(Partners.Company(S("name"))),
            "match_partners" => MatchNode(c),
            "without_party" => Partners.WithoutParty(S("title"), c["names"]!.AsArray().Select(n => (string?)n))!,
            "amount" => PaperlessValues.Amount(S("text")) ?? "",
            "field_value" => FieldValueNode(S("kind"), PaperlessValues.ForField(S("kind"), S("value"))),
            "unread" => JsonValue.Create(Reviewer.IsUnreadableTitle(S("title"))),
            "review" => ReviewNode(c),
            "request" => RequestNode(S("text")),
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, null),
        };
    }

    // The parts of the request OmNom's first pass sends: the prompt up to the rules, the rules, the user message, the settings.
    static JsonObject RequestNode(string text)
    {
        const string RulesStart = "Regeln und zulässige Werte:\n";
        var system = MetadataPrompt.System(Context, Tags, text);
        var head = system[..(system.IndexOf(RulesStart, StringComparison.Ordinal) + RulesStart.Length)];
        var rules = system[head.Length..system.IndexOf('\n', head.Length)];
        return new JsonObject
        {
            ["head"] = head,
            ["rules"] = JsonNode.Parse(rules),
            ["user"] = JsonNode.Parse(MetadataPrompt.User(text)),
            ["settings"] = new JsonObject
            {
                ["model"] = new Kenny.Core.Configuration.MistralOptions().Model,
                ["temperature"] = MistralChatClient.Temperature,
                ["response_format"] = new JsonObject { ["type"] = MistralChatClient.ResponseFormat },
            },
        };
    }

    static JsonObject ReviewNode(JsonObject c)
    {
        var reply = ModelReply.Parse(c["reply"]!.ToJsonString());
        var result = Reviewer.Review(reply, (string)c["text"]!, Context, Tags);
        var p = result.Proposed;

        var outList = new JsonArray();
        void Out(string key, string? value)
        {
            if (value is not null)
                outList.Add(new JsonArray(key, value));
        }
        Out("Datum", p.Date);
        Out("Korrespondent", p.Correspondent);
        Out("Typ", p.DocumentType);
        foreach (var (key, value) in p.Fields)
            Out(key, value);
        foreach (var tag in p.Tags)
            Out("Tag " + tag, tag);

        var checks = new JsonArray([.. result.Checks.Select(k => (JsonNode)new JsonArray(
            k.Label.Key, k.Value, k.Quote, Grade(k.Evidence), k.Target.Key, ValueGradeText(k.Grade), k.Reason is { } r ? ReasonText(r) : ""))]);
        var notes = new JsonArray([.. result.Notes.Select(n => (JsonNode)NoteText(n))]);
        return new JsonObject
        {
            ["out"] = outList,
            ["checks"] = checks,
            ["tags"] = string.Join(", ", p.Tags),
            ["notes"] = notes,
            ["status"] = result.Status switch
            {
                ReviewStatus.NeedsReview => "Prüfen",
                ReviewStatus.QuickReview => "Kurz prüfen",
                _ => "Vorschlag",
            },
        };
    }

    static JsonObject MatchNode(JsonObject c)
    {
        var names = c["names"]!.AsObject().Select(p => new KeyValuePair<string, int>(p.Key, (int)p.Value!)).ToList();
        var existing = c["existing"]!.AsArray().Select(n => (string)n!).ToList();
        var result = new JsonObject();
        foreach (var (name, match) in Partners.Match(names, existing))
        {
            result[name] = new JsonArray(match.Name, match.Kind switch
            {
                PartnerMatchKind.Existing => "Vorhanden",
                PartnerMatchKind.New => "Neu",
                _ => "Unklar",
            });
        }
        return result;
    }

    static JsonArray CompanyNode((string Core, IReadOnlyList<string> Forms) company) =>
        new JsonArray(company.Core, new JsonArray([.. company.Forms.Select(f => (JsonNode)f)]));

    static JsonArray FieldValueNode(string kind, FieldValue value) => new JsonArray(value.Value, value.Problem switch
    {
        null => "",
        FieldValueProblem.AmountOrCurrencyUnclear => "Betrag oder Währung nicht eindeutig",
        FieldValueProblem.DateFormat => "Datumsformat",
        FieldValueProblem.TooLong => "Länger als 128 Zeichen",
        _ => $"Feldtyp {kind} wird nicht unterstützt",
    });

    static JsonNode Grade(EvidenceGrade grade) => grade switch
    {
        EvidenceGrade.Verbatim => "Wörtlich",
        EvidenceGrade.Normalised => "Normalisiert",
        EvidenceGrade.Fragments => "Fragmente",
        _ => "Offen",
    };

    static JsonNode Period(PeriodMatch match) => match switch
    {
        PeriodMatch.Direct => "direkt",
        PeriodMatch.Derived => "Zeitraum aus Monat oder Jahr abgeleitet",
        _ => "",
    };

    static string ValueGradeText(ValueGrade grade) => grade switch
    {
        ValueGrade.TextMatch => "Texttreffer",
        ValueGrade.Review => "Prüfen",
        ValueGrade.HeldBack => "Zurückgestellt",
        _ => "Manuell",
    };

    static string NoteText(ReviewNote note) => note.Kind switch
    {
        ReviewNoteKind.Value => note.Target!.Key + " · " + ReasonText(note.Reason!.Value),
        ReviewNoteKind.TitleHasDocumentNumber => "Titel enthält mögliche Dokumentnummer",
        ReviewNoteKind.Missing => note.Target!.Key + " offen",
        _ => note.Text ?? "",
    };

    static string ReasonText(ReviewReason reason) => reason switch
    {
        ReviewReason.OutsideRules => "Außerhalb der Regeln",
        ReviewReason.MultipleValues => "Mehrere Werte",
        ReviewReason.MultipleDocuments => "Mehrfachbeleg",
        ReviewReason.OwnSide => "Eigene Seite",
        ReviewReason.CheckIssuer => "Aussteller prüfen",
        ReviewReason.CheckDateReference => "Datumsbezug prüfen",
        ReviewReason.CutOffInsteadOfPeriod => "Stichtag statt Zeitraum prüfen",
        ReviewReason.DateFormat => "Datumsformat",
        ReviewReason.CheckAmount => "Betrag prüfen",
        ReviewReason.CheckNumber => "Nummer prüfen",
        ReviewReason.NoClearCustomerNumber => "Keine eindeutige Kundennummer",
        ReviewReason.NoProductReference => "Produktbezug fehlt",
        ReviewReason.CheckDepotNumber => "Depotnummer prüfen",
        ReviewReason.CheckPaymentDate => "Zahlungsdatum prüfen",
        ReviewReason.NoTextMatch => "Kein Texttreffer",
        ReviewReason.NotAnInvoice => "Kein Rechnungsbeleg",
        ReviewReason.ManualOnly => "Nur manuell · keine automatische Zuordnung",
        ReviewReason.InheritanceNotEvidenced => "Erbfall nicht belegt",
        ReviewReason.TypeMismatch => "Typ passt nicht",
        ReviewReason.VehicleConflict => "Fahrzeugkonflikt",
        ReviewReason.NameOnlyInText => "Name nur im Dokumenttext gefunden",
        ReviewReason.TypeWithoutQuote => "Typ ohne bestätigtes Zitat",
        ReviewReason.PeriodDerived => "Zeitraum aus Monat oder Jahr abgeleitet",
        ReviewReason.LabelOnlyInText => "Bezeichnung nur im Dokumenttext gefunden",
        _ => reason.ToString(),
    };

    // match_partners returns a mapping; its order carries no meaning.
    static string Sorted(string json) =>
        new JsonObject(JsonNode.Parse(json)!.AsObject().OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString(Json);

    static string Describe(JsonObject c)
    {
        var copy = c.DeepClone().AsObject();
        copy.Remove("expected");
        copy.Remove("reply");
        var text = copy.ToJsonString(Json);
        return text.Length > 160 ? text[..160] + "…" : text;
    }
}
