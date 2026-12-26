using System.Text.Json.Nodes;
using Kenny.Core.Rules;
using Kenny.Core.Tags;

namespace Kenny.Tests.Tags;

public sealed class TagCatalogTests
{
    [Fact]
    public void A_rule_alone_is_sent_as_text_and_a_fuller_definition_as_an_object()
    {
        var catalog = new TagCatalog(
        [
            new TagDefinition("Versicherung") { Rule = "Policen und Beitragsrechnungen." },
            new TagDefinition("Familie Muster")
            {
                Rule = "Alles, was Familie Muster betrifft.",
                Exclusion = "Werbung.",
                Reach = TagReach.Mentioned,
                Subjects = [new TagSubject("Erika Muster", ["E. Muster", "Musterweg 5"])],
            },
            new TagDefinition("Archiv"),
            new TagDefinition("Bezahlt") { Mode = TagMode.Manual },
        ]);

        var tags = catalog.PromptJson();

        Assert.Equal(["Versicherung", "Familie Muster"], tags.Select(tag => tag.Key));
        Assert.Equal("Policen und Beitragsrechnungen.", (string?)tags["Versicherung"]);
        var family = tags["Familie Muster"]!.AsObject(); // asserted present above
        Assert.Equal("Alles, was Familie Muster betrifft.", (string?)family["regel"]);
        Assert.Equal("Werbung.", (string?)family["nicht"]);
        Assert.Equal(["E. Muster", "Musterweg 5"], family["betrifft"]!["Erika Muster"]!.AsArray().Select(term => (string?)term));
        Assert.Contains("im Dokument vorkommt", (string?)family["reichweite"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_yearly_definition_governs_its_years_unless_a_year_has_its_own_definition()
    {
        var yearly = new TagDefinition("Steuer JJJJ") { Rule = "Belege für die Steuererklärung.", Mode = TagMode.Suggest };
        var own = new TagDefinition("Steuer 2023") { Rule = "Nur Belege für die berichtigte Erklärung." };
        var catalog = new TagCatalog([yearly, own, new TagDefinition("Steuer 2022")]);

        Assert.Same(yearly, catalog.Find("Steuer 2024"));
        Assert.Same(yearly, catalog.Find("Steuer 2022"));
        Assert.Same(own, catalog.Find("Steuer 2023"));
        Assert.Null(catalog.Find("Steuer 24"));
        Assert.Null(catalog.Find("Steuer 2024 Nachtrag"));
        Assert.Null(catalog.Find("Kfz-Steuer 2024"));
    }

    [Fact]
    public void An_imported_context_suggests_tax_tags_and_leaves_status_tags_to_a_person()
    {
        var raw = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Rules", "Parity", "context.json")))!.AsObject();
        var rules = raw["tagregeln"]!.AsObject(); // the parity context has tag rules
        rules["Steuerrelevant"] = "Belege für die Steuererklärung.";
        rules["ToDo"] = "Noch zu erledigen.";

        var catalog = TagCatalog.FromContext(ArchiveContext.Parse(raw.ToJsonString()));

        Assert.Equal(TagMode.Suggest, catalog.Find("Steuerrelevant")?.Mode);
        Assert.Equal(TagMode.Manual, catalog.Find("ToDo")?.Mode);
        Assert.Equal(TagMode.Prefill, catalog.Find("Versicherung")?.Mode);
    }
}
