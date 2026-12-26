using System.Net;
using System.Text.Json.Nodes;
using Kenny.Core.Configuration;
using Kenny.Core.Paperless;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Paperless;

/// <summary>The reads Kenny keeps for the later import (docs/paperless-import-notes.md).</summary>
public sealed class PaperlessReadTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Labels_and_custom_fields_are_read_with_the_service_token()
    {
        await using var harness = new ReadHarness();
        harness.Paperless.AddLabel(harness.Paperless.Tags, "Steuer");
        harness.Paperless.AddField("Rechnungsbetrag", "monetary");

        var tags = await harness.PaperlessClient.LabelsAsync(LabelKind.Tag, retry: false, Ct);
        var fields = await harness.PaperlessClient.CustomFieldsAsync(retry: false, Ct);

        Assert.Equal(["Steuer"], tags.Value?.Select(t => t.Name));
        Assert.Equal(("Rechnungsbetrag", "monetary"), (fields.Value?.Single().Name, fields.Value?.Single().DataType));
    }

    [Fact]
    public async Task Document_content_is_read_only_when_asked_for()
    {
        await using var harness = new ReadHarness();
        var stored = harness.Paperless.AddDocument("Testrechnung");

        var without = await harness.PaperlessClient.DocumentAsync(stored.Id, withContent: false, Ct);
        var with = await harness.PaperlessClient.DocumentAsync(stored.Id, withContent: true, Ct);

        Assert.Equal("Testrechnung", without.Value?.Title);
        Assert.Null(without.Value?.Content);
        Assert.Equal(stored.Content, with.Value?.Content);
    }

    [Fact]
    public async Task Paged_rest_reads_match_the_synthetic_export_on_each_run()
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        var export = Seed(fake);

        var first = await harness.PaperlessClient.CheckCoverageAsync(export, Ct);
        var requests = fake.Requests.ToArray();
        fake.Requests.Clear();
        var second = await harness.PaperlessClient.CheckCoverageAsync(fake.Export(), Ct);

        Assert.True(first.Succeeded);
        Assert.Equal(2, first.Value);
        Assert.Equal(first, second);
        Assert.Equal(requests, fake.Requests);
        Assert.Equal(2, fake.Count("GET api/documents"));
        Assert.Equal(2, fake.Count("GET api/tags"));
        Assert.All(export.Documents, entry =>
        {
            Assert.Equal(1, fake.Count($"GET api/documents/{entry.Document.Id}"));
            Assert.Equal(1, fake.Count($"GET api/documents/{entry.Document.Id}/download"));
        });
        Assert.All(requests, r => Assert.StartsWith("GET ", r, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Coverage_compares_note_contents_without_requiring_export_and_api_order_to_match()
    {
        await using var harness = new ReadHarness();
        var stored = harness.Paperless.AddDocument("Synthetic document");
        stored.Notes.AddRange(["Synthetic first", "Synthetic first", "Synthetic second"]);
        var export = harness.Paperless.Export();
        stored.Notes.Reverse();

        var result = await harness.PaperlessClient.CheckCoverageAsync(export, Ct);

        Assert.True(result.Succeeded);
        stored.Notes.RemoveAt(0);
        var missing = await harness.PaperlessClient.CheckCoverageAsync(export, Ct);
        AssertFailure(missing, PaperlessProblem.InconsistentSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_self_consistent_filtered_inventory_does_not_prove_coverage(bool replaceHidden)
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        var export = Seed(fake);
        fake.HiddenDocuments.Add(fake.Documents[1].Id);
        if (replaceHidden)
            fake.AddDocument("Synthetic replacement");

        AssertFailure(await harness.PaperlessClient.CheckCoverageAsync(export, Ct), PaperlessProblem.IncompleteInventory);
        Assert.DoesNotContain(fake.Requests, request => request.StartsWith("GET api/documents/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("early end", PaperlessProblem.IncompleteInventory)]
    [InlineData("duplicate", PaperlessProblem.InconsistentSource)]
    [InlineData("count change", PaperlessProblem.InconsistentSource)]
    [InlineData("loop", PaperlessProblem.InconsistentSource)]
    [InlineData("missing next", PaperlessProblem.InvalidResponse)]
    public async Task A_broken_page_chain_never_returns_a_partial_count(string fault, PaperlessProblem problem)
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        var export = Seed(fake);
        fake.ChangeResponse = (path, page, body) =>
        {
            if (path != "api/documents")
                return;
            switch (fault, page)
            {
                case ("early end", 1): body["next"] = null; break;
                case ("duplicate", 2): body["results"] = new JsonArray(new JsonObject { ["id"] = fake.Documents[0].Id }); break;
                case ("count change", 2): body["count"] = 1; break;
                case ("loop", 1): body["next"] = "/api/documents/?page=1"; break;
                case ("missing next", 1): body.Remove("next"); break;
            }
        };

        AssertFailure(await harness.PaperlessClient.CheckCoverageAsync(export, Ct), problem);
    }

    [Theory]
    [InlineData("api/documents", HttpStatusCode.Unauthorized, PaperlessProblem.Unauthorized)]
    [InlineData("api/custom_fields", HttpStatusCode.Forbidden, PaperlessProblem.Forbidden)]
    [InlineData("detail", HttpStatusCode.NotFound, PaperlessProblem.NotFound)]
    [InlineData("original", HttpStatusCode.Forbidden, PaperlessProblem.Forbidden)]
    public async Task Denied_or_missing_reads_fail_with_the_source_status(string route, HttpStatusCode status, PaperlessProblem problem)
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        var export = Seed(fake);
        var detail = $"api/documents/{fake.Documents[1].Id}";
        var path = route switch { "detail" => detail, "original" => detail + "/download", _ => route };
        fake.ReadFailure = requested => requested == path ? status : null;

        var result = await harness.PaperlessClient.CheckCoverageAsync(export, Ct);

        AssertFailure(result, problem);
        Assert.Equal((int)status, result.Status);
    }

    [Theory]
    [InlineData("id", PaperlessProblem.InvalidResponse)]
    [InlineData("content", PaperlessProblem.InvalidResponse)]
    [InlineData("changed content", PaperlessProblem.InconsistentSource)]
    [InlineData("notes", PaperlessProblem.InvalidResponse)]
    [InlineData("title", PaperlessProblem.InconsistentSource)]
    [InlineData("tags", PaperlessProblem.InconsistentSource)]
    [InlineData("custom_fields", PaperlessProblem.InconsistentSource)]
    [InlineData("original", PaperlessProblem.InconsistentSource)]
    public async Task Every_document_must_match_the_export_for_all_covered_reads(string fault, PaperlessProblem problem)
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        var export = Seed(fake);
        var stored = fake.Documents[0];
        if (fault == "original")
            stored.Original = stored.Archive;
        fake.ChangeResponse = (path, _, body) =>
        {
            if (path != $"api/documents/{stored.Id}")
                return;
            switch (fault)
            {
                case "id": body["id"] = fake.Documents[1].Id; break;
                case "content" or "notes": body.Remove(fault); break;
                case "changed content": body["content"] = ""; break;
                case "title": body["title"] = "Different synthetic title"; break;
                case "custom_fields" or "tags": body[fault] = new JsonArray(); break;
            }
        };

        AssertFailure(await harness.PaperlessClient.CheckCoverageAsync(export, Ct), problem);
    }

    [Fact]
    public async Task A_document_link_must_resolve_even_if_the_export_and_rest_agree()
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        Seed(fake);
        fake.Documents[0].Fields[fake.CustomFields.Single(f => f.DataType == "documentlink").Id] = new JsonArray(99999);

        AssertFailure(await harness.PaperlessClient.CheckCoverageAsync(fake.Export(), Ct), PaperlessProblem.InconsistentSource);
    }

    [Fact]
    public async Task Missing_catalog_entries_are_detected_even_when_not_assigned()
    {
        await using var harness = new ReadHarness();
        var fake = harness.Paperless;
        Seed(fake);
        var unused = fake.AddLabel(fake.Tags, "Synthetic unused tag");
        var export = fake.Export();
        fake.Tags.Remove(unused);

        AssertFailure(await harness.PaperlessClient.CheckCoverageAsync(export, Ct), PaperlessProblem.IncompleteInventory);
    }

    static void AssertFailure(PaperlessResult<int?> result, PaperlessProblem problem)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(problem, result.Problem);
        Assert.Null(result.Value);
    }

    static PaperlessCoverageSource Seed(FakePaperless fake)
    {
        fake.PageSize = 1;
        var first = fake.AddDocument("Synthetic record A");
        var second = fake.AddDocument("Synthetic record B");
        second.Original = "second synthetic original"u8.ToArray();
        second.Content = "";
        second.Owner = null;
        first.Correspondent = fake.AddLabel(fake.Correspondents, "Synthetic sender").Id;
        first.DocumentType = fake.AddLabel(fake.DocumentTypes, "Synthetic type").Id;
        first.StoragePath = fake.AddLabel(fake.StoragePaths, "Synthetic path").Id;
        var parent = fake.AddLabel(fake.Tags, "Synthetic parent");
        first.Tags.Add(fake.AddLabel(fake.Tags, "Synthetic child", parent.Id).Id);
        first.Fields.Add(fake.AddField("Synthetic link", "documentlink").Id, new JsonArray(second.Id));
        first.Fields.Add(fake.AddField("Synthetic amount", "monetary").Id, JsonValue.Create("EUR12.34"));
        first.Notes.Add("Synthetic note");
        return fake.Export();
    }

    sealed class ReadHarness : IAsyncDisposable
    {
        readonly TempFolder _folder = new();
        readonly ServiceProvider _services;

        public ReadHarness()
        {
            var file = Path.Combine(_folder.Path, "test-auth");
            File.WriteAllText(file, FakePaperless.Token);
            var services = new ServiceCollection();
            services.AddOptions<KennyOptions>().Configure(o => o.Paperless.TokenFile = file);
            services.AddSingleton<PaperlessToken>();
            services.AddSingleton(new PaperlessTimings { Attempts = 1 });
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(Random.Shared);
            services.AddHttpClient<PaperlessClient>(http => http.BaseAddress = new Uri("http://paperless.test/"))
                .ConfigurePrimaryHttpMessageHandler(() => Paperless);
            _services = services.BuildServiceProvider();
        }

        public FakePaperless Paperless { get; } = new();

        public PaperlessClient PaperlessClient => _services.GetRequiredService<PaperlessClient>();

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            Paperless.Dispose();
            _folder.Dispose();
        }
    }
}
