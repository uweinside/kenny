using System.Text.Json.Nodes;
using Kenny.Core.Ai;
using Kenny.Core.Rules;
using Kenny.Core.Tags;

namespace Kenny.Tests.Rules;

/// <summary>Where kenny differs from OmNom: configurable special cases, context loading, lenient replies.</summary>
public sealed class KennyRuleTests
{
    static ArchiveContext Context(Action<JsonObject>? change = null)
    {
        var raw = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Rules", "Parity", "context.json")))!.AsObject();
        change?.Invoke(raw);
        return ArchiveContext.Parse(raw.ToJsonString());
    }

    static ModelReply Reply(string correspondent = "", string correspondentQuote = "", params (string Name, string Quote)[] tags) =>
        new("Titel", null, "", correspondent, correspondentQuote, "Rechnung", "Rechnung", [.. tags.Select(t => new TagProposal(t.Name, t.Quote))],
            [], "Kurz.", "", "", []);

    // Without its own catalog a test reads the context's tag rules as a first import would.
    static ReviewResult Review(ModelReply reply, string text, ArchiveContext context, TagCatalog? tags = null) =>
        Reviewer.Review(reply, text, context, tags ?? TagCatalog.FromContext(context));

    [Fact]
    public void A_tag_is_filled_in_suggested_or_left_to_a_person_as_its_mode_says()
    {
        var tags = new TagCatalog(
        [
            new TagDefinition("Versicherung") { Rule = "Policen und Beitragsrechnungen." },
            new TagDefinition("Steuer JJJJ") { Rule = "Belege für die Steuererklärung.", Mode = TagMode.Suggest },
            new TagDefinition("Bezahlt") { Mode = TagMode.Manual },
        ]);
        const string text = "Beitragsrechnung zur Versicherung, steuerlich absetzbar, bezahlt am 3. März";

        var result = Review(
            Reply(tags: [("Versicherung", "Versicherung"), ("Steuer 2024", "steuerlich absetzbar"), ("Bezahlt", "bezahlt am 3. März")]),
            text, Context(), tags);

        Assert.Equal(["Versicherung"], result.Proposed.Tags);
        var tax = Assert.Single(result.Checks, c => c.Target.Name == "Steuer 2024");
        Assert.Equal((ValueGrade.HeldBack, ReviewReason.SuggestOnly), (tax.Grade, tax.Reason));
        var paid = Assert.Single(result.Checks, c => c.Target.Name == "Bezahlt");
        Assert.Equal((ValueGrade.Manual, ReviewReason.ManualOnly), (paid.Grade, paid.Reason));
    }

    [Fact]
    public void A_suggested_tag_that_fails_a_check_shows_that_check()
    {
        var tags = new TagCatalog([new TagDefinition("Steuerrelevant") { Rule = "Belege für die Steuererklärung.", Mode = TagMode.Suggest }]);

        var result = Review(Reply(tags: [("Steuerrelevant", "steht nicht im Text")]), "Rechnung über Büromaterial", Context(), tags);

        Assert.Equal(ReviewReason.NoTextMatch, Assert.Single(result.Checks, c => c.Target.Kind == TargetKind.Tag).Reason);
    }

    [Fact]
    public void A_tag_without_a_rule_or_subjects_is_not_proposed()
    {
        var tags = new TagCatalog([new TagDefinition("Archiv")]);

        var result = Review(Reply(tags: [("Archiv", "Archiv")]), "Für das Archiv", Context(), tags);

        Assert.Empty(result.Proposed.Tags);
        Assert.Equal(ReviewReason.OutsideRules, Assert.Single(result.Checks, c => c.Target.Kind == TargetKind.Tag).Reason);
    }

    [Fact]
    public void Vehicle_keyword_selects_the_vehicle_context()
    {
        var context = Context(raw => raw["fahrzeuge"]!["Wohnmobil"]!["stichworte"] = new JsonArray("kastenwagen"));

        var selected = ContextSelector.Select(context, "Angebot für Ihren KASTENWAGEN");

        Assert.Equal("Reisemobil 600", (string?)selected["Wohnmobil"]);
    }

    [Fact]
    public void Vehicles_configured_as_conflicting_cannot_both_be_tagged()
    {
        var context = Context(raw => raw["fahrzeugkonflikte"] = new JsonArray(new JsonArray("Wohnmobil", "Familienauto")));
        const string text = "Werkstatt: Wohnmobil und Familienauto";

        var result = Review(Reply(tags: [("Wohnmobil", "Wohnmobil"), ("Familienauto", "Familienauto")]), text, context);

        Assert.All(result.Checks.Where(c => c.Target.Kind == TargetKind.Tag), c => Assert.Equal(ReviewReason.VehicleConflict, c.Reason));
        Assert.Equal(ReviewStatus.NeedsReview, result.Status);
    }

    [Fact]
    public void The_other_vehicles_plate_in_the_text_is_a_conflict()
    {
        var context = Context(raw => raw["fahrzeugkonflikte"] = new JsonArray(new JsonArray("Wohnmobil", "Familienauto")));

        var result = Review(Reply(tags: [("Wohnmobil", "Wohnmobil")]), "Wohnmobil, Kennzeichen B-XY 123", context);

        Assert.Equal(ReviewReason.VehicleConflict, Assert.Single(result.Checks, c => c.Target.Kind == TargetKind.Tag).Reason);
    }

    [Fact]
    public void Without_configured_conflicts_both_vehicles_are_proposed()
    {
        var result = Review(Reply(tags: [("Wohnmobil", "Wohnmobil"), ("Familienauto", "Familienauto")]), "Wohnmobil und Familienauto", Context());

        Assert.Equal(["Wohnmobil", "Familienauto"], result.Proposed.Tags);
    }

    [Fact]
    public void Configured_spelling_replaces_an_accepted_correspondent()
    {
        var context = Context(raw => raw["korrespondenten"]!["schreibweisen"] = new JsonObject { ["beispielshop.de"] = "beispielshop.de AG" });

        var result = Review(Reply("Beispielshop.de GmbH & Co", "Beispielshop.de GmbH & Co"), "Beispielshop.de GmbH & Co, Rechnung", context);

        Assert.Equal("beispielshop.de AG", result.Proposed.Correspondent);
    }

    [Fact]
    public void Context_without_a_required_key_is_refused()
    {
        var ex = Assert.Throws<FormatException>(() => Context(raw => raw.Remove("zusatzfelder")));

        Assert.Contains("zusatzfelder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Context_adds_the_two_fields_omnom_adds()
    {
        var context = Context();

        Assert.Equal("Geldbetrag", context.CustomFieldKind("Zahlungsbetrag"));
        Assert.Equal("Datum", context.CustomFieldKind("Ablesefrist"));
    }

    [Fact]
    public void The_example_context_in_the_repository_loads()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        var context = ArchiveContext.Load(Path.Combine(root, "examples", "context.example.json"));

        Assert.NotEmpty(context.Persons);
    }

    [Fact]
    public void Reply_reads_non_strings_and_non_objects_leniently()
    {
        var reply = ModelReply.Parse("""
            {"titel":"T","datum":20240301,"datumsbeleg":5,"korrespondent":null,"typ":"Rechnung",
             "tags":["x",{"name":"Erika","beleg":"Erika"}],"felder":[{"name":"Rechnungsbetrag","wert":0},{"name":"Kundennummer","wert":"1"}],
             "kurz":"K","unsicher":true,"entscheidung":"","nicht_vorhanden":["datum",3]}
            """);

        Assert.Null(reply.Date);
        Assert.Equal("5", reply.DateQuote);
        Assert.Null(reply.Correspondent);
        Assert.Single(reply.Tags);
        Assert.Null(reply.Fields[0].Value);
        Assert.Null(reply.Fields[0].ValueForComparison);
        Assert.Equal("1", reply.Fields[1].Value);
        Assert.Equal("True", reply.Uncertain);
        Assert.Equal(["datum"], reply.NotPresent);
    }

    [Theory]
    [InlineData("Straße", "strasse")]
    [InlineData("  Ä\tB\u001Fc  ", "ä b c")]
    [InlineData("ﬁnanz", "finanz")]
    public void Norm_folds_case_like_python(string input, string expected)
    {
        Assert.Equal(expected, Text.Norm(input));
    }

    [Fact]
    public void Flat_drops_accents_and_punctuation()
    {
        Assert.Equal("mullerstrasse12", Text.Flat("Müller-Straße 12"));
    }

    [Fact]
    public void Context_vehicles_that_exclude_each_other_are_held_back_as_proposed_tags()
    {
        var context = ArchiveContext.Load(Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json"));
        var catalog = new TagCatalog(ContextTags.For(context));
        static TagDecision Decision(string name) => new(
            name, name, EvidenceGrade.Verbatim, ValueGrade.Review, null, "Fahrzeug", "", [TagSignal.Model, TagSignal.Text], TaggingVerdictKind.Yes);

        var result = Reviewer.Review(Reply(), "Fahrzeug", context, catalog, [Decision("Familienauto"), Decision("Wohnmobil")]);

        Assert.Empty(result.Proposed.Tags);
        Assert.All(result.Checks.Where(c => c.Target.Kind == TargetKind.Tag), c => Assert.Equal(ReviewReason.VehicleConflict, c.Reason));
    }
}
