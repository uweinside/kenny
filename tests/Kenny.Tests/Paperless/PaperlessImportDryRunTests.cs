using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core.Documents;
using Kenny.Core.Paperless;
using static Kenny.Core.Paperless.PaperlessImportReport;

namespace Kenny.Tests.Paperless;

public sealed class PaperlessImportDryRunTests
{
    const string Source = "paperless:synthetic";

    [Fact]
    public void Dry_run_maps_Kenny_types_by_source_identity_and_keeps_exact_duplicates_separate()
    {
        using var fake = new FakePaperless();
        var first = fake.AddDocument("Synthetic title");
        var second = fake.AddDocument("Another synthetic title");
        var third = fake.AddDocument("Synthetic different original");
        third.Original = [1, 2, 3];
        first.Created = "2026-01-02";
        var tag = fake.AddLabel(fake.Tags, "Same name");
        first.Tags.Add(tag.Id);
        first.Correspondent = tag.Id;
        var money = fake.AddField("Synthetic amount", "monetary");
        first.Fields[money.Id] = "EUR-12.50";
        var integer = fake.AddField("Synthetic count", "integer");
        first.Fields[integer.Id] = 42;
        var boolean = fake.AddField("Synthetic flag", "boolean");
        first.Fields[boolean.Id] = false;
        var missing = fake.AddField("Synthetic empty field", "string");
        first.Fields[missing.Id] = null;
        var export = fake.Export() with { Correspondents = [new(tag.Id, tag.Name)] };
        var lowercase = export.Documents[0] with { OriginalSha256 = export.Documents[0].OriginalSha256.ToLowerInvariant() };
        export = export with { Documents = [lowercase, export.Documents[1], export.Documents[2]] };

        var plan = PaperlessImportDryRun.Map(export, Source);
        var entry = plan.Documents[0];
        Assert.Equal(new(Source, first.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), 1), entry.Source);
        Assert.NotEqual(entry.Source, plan.Documents[1].Source);
        Assert.Equal(new DateOnly(2026, 1, 2), entry.Date);
        Assert.Equal(tag.Id, entry.Correspondent);
        Assert.Equal([tag.Id], entry.Tags);
        Assert.Contains(plan.Vocabulary, row => row.Id == tag.Id && row.Kind == SourceKind.Correspondent);
        Assert.Contains(plan.Vocabulary, row => row.Id == tag.Id && row.Kind == SourceKind.Tag);
        Assert.Equal(new(money.Id, money.Name, DocumentFieldKind.Money, null, null, null, -12.50m, null, "EUR"), entry.Fields[0]);
        Assert.Equal(42L, entry.Fields[1].WholeNumber);
        Assert.False(entry.Fields[2].Boolean);
        Assert.Equal([first.Id, second.Id], Assert.Single(plan.Report.ExactDuplicates));
        Assert.Contains(new InventoryCount(SourceKind.Document, 3, 3), plan.Report.Inventory);
        Assert.Contains(new InventoryCount(SourceKind.CustomField, 4, 4), plan.Report.Inventory);
        Assert.Equal(3, plan.Report.ExpectedOriginalReferences);
        Assert.Equal(2, plan.Report.ExpectedDistinctOriginals);
        Assert.Equal(1, plan.Report.ExpectedTagAssignments);
        Assert.Equal(3, plan.Report.ExpectedFieldValues);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void Dry_run_reports_unsupported_values_and_unresolved_relationships_without_disclosing_data()
    {
        using var fake = new FakePaperless();
        var first = fake.AddDocument("Synthetic private title");
        var second = fake.AddDocument("Synthetic link target");
        first.Notes.Add("Synthetic private note");
        first.Content = "Synthetic private text";
        first.StoragePath = 999;
        var tag = fake.AddLabel(fake.Tags, "Synthetic child", parent: 998);
        first.Tags.Add(tag.Id);
        first.Tags.Add(997);
        var link = fake.AddField("Synthetic links", "documentlink");
        first.Fields[link.Id] = new JsonArray(second.Id, 996, "bad");
        var unknown = fake.AddField("Synthetic selection", "select");
        first.Fields[unknown.Id] = "Synthetic private value";
        var date = fake.AddField("Synthetic date", "date");
        first.Fields[date.Id] = "2026-02-30";

        var plan = PaperlessImportDryRun.Map(fake.Export(), Source);
        Assert.Contains(new Issue(IssueKind.Unsupported, SourceKind.CustomField, unknown.Id, "data_type", "no-target-type"), plan.Report.Issues);
        Assert.Equal(first.Notes, plan.Documents[0].SourceDocument.Notes);
        Assert.Equal(first.Content, plan.Documents[0].SourceDocument.Content);
        Assert.Contains(new Issue(IssueKind.UnresolvedLink, SourceKind.Tag, tag.Id, "parent", "missing-or-ambiguous-target", 998), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.UnresolvedLink, SourceKind.Document, first.Id, "storage_path", "missing-or-ambiguous-target", 999), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.UnresolvedLink, SourceKind.Document, first.Id, "tags", "missing-or-ambiguous-target", 997), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.UnresolvedLink, SourceKind.Document, first.Id, "documentlink", "missing-or-ambiguous-target", 996, link.Id), plan.Report.Issues);
        Assert.DoesNotContain(plan.Report.Issues, issue => issue.Field == "documentlink" && issue.RelatedId == second.Id);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Document, first.Id, "documentlink", "invalid-value", FieldId: link.Id), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Document, first.Id, "custom_fields", "invalid-value", date.Id), plan.Report.Issues);
        Assert.Empty(plan.Documents[0].Fields);
        Assert.DoesNotContain("Synthetic private", JsonSerializer.Serialize(plan.Report), StringComparison.Ordinal);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void Dry_run_repeats_byte_for_byte_and_excludes_ambiguous_inventory_rows()
    {
        using var fake = new FakePaperless();
        var first = fake.AddDocument("Synthetic first");
        var second = fake.AddDocument("Synthetic second");
        var tag = fake.AddLabel(fake.Tags, "Synthetic tag");
        first.Tags.AddRange([tag.Id, tag.Id, 700]);
        first.Created = "bad-date";
        var export = fake.Export();
        export = export with
        {
            Documents = [export.Documents[0] with { OriginalSha256 = "bad-hash" }, export.Documents[1], export.Documents[1]],
            Tags = [.. export.Tags, new(700, "Synthetic ambiguous"), new(700, "Synthetic conflict"), new(0, "Invalid")],
        };
        var reordered = export with
        {
            Documents = export.Documents.Reverse().Select(entry => entry with
            {
                Document = entry.Document with { Tags = entry.Document.Tags.Reverse().ToArray() },
            }).ToArray(),
            Tags = export.Tags.Reverse().ToArray(),
        };

        var plan = PaperlessImportDryRun.Map(export, Source);
        var repeated = PaperlessImportDryRun.Map(reordered, Source);
        Assert.Equal(JsonSerializer.Serialize(plan.Report), JsonSerializer.Serialize(repeated.Report));
        Assert.Contains(new InventoryCount(SourceKind.Document, 3, 1), plan.Report.Inventory);
        Assert.Contains(new InventoryCount(SourceKind.Tag, 4, 1), plan.Report.Inventory);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Document, second.Id, "id", "duplicate-source-id"), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Tag, 0, "id", "invalid-source-id"), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Document, first.Id, "tags", "duplicate-assignment", tag.Id), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.UnresolvedLink, SourceKind.Document, first.Id, "tags", "missing-or-ambiguous-target", 700), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Document, first.Id, "created", "invalid-date"), plan.Report.Issues);
        Assert.Contains(new Issue(IssueKind.Discrepancy, SourceKind.Document, first.Id, "original", "invalid-sha256"), plan.Report.Issues);
        var mapped = Assert.Single(plan.Documents);
        Assert.Equal([tag.Id], mapped.Tags);
        Assert.Null(mapped.Date);
        Assert.Null(mapped.OriginalSha256);
        Assert.Equal(0, plan.Report.ExpectedOriginalReferences);
        Assert.Empty(fake.Requests);
    }
}
