using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kenny.Core.Paperless;

namespace Kenny.Tests.Paperless;

public sealed class PaperlessExportSourceTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    const string Manifest = """
        [
          {"model":"documents.correspondent","pk":3,"fields":{"name":"Synthetic correspondent"}},
          {"model":"documents.documenttype","pk":4,"fields":{"name":"Synthetic type"}},
          {"model":"documents.tag","pk":5,"fields":{"name":"Synthetic tag","tn_parent":null}},
          {"model":"documents.storagepath","pk":6,"fields":{"name":"Synthetic path"}},
          {"model":"documents.customfield","pk":7,"fields":{"name":"Synthetic field","data_type":"string"}},
          {"model":"documents.customfieldinstance","pk":8,"fields":{"document":1,"field":7,"value_text":"Synthetic value"}},
          {"model":"documents.note","pk":9,"fields":{"document":1,"note":"Synthetic note"}},
          {"model":"documents.document","pk":1,"__exported_file_name__":"originals/one.pdf","fields":{
            "title":"Synthetic document","created":"2026-12-19","correspondent":3,"document_type":4,
            "tags":[5],"owner":2,"storage_path":6,"content":"Synthetic text","mime_type":"application/pdf"}}
        ]
        """;

    [Fact]
    public async Task Reads_an_independent_export_with_originals_and_source_metadata()
    {
        using var folder = new TempFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "originals"));
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "manifest.json"), Manifest, Ct);
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "originals", "one.pdf"), "synthetic bytes", Ct);

        var source = await PaperlessExportSource.ReadAsync(folder.Path, Ct);
        var export = source.Export();
        var document = Assert.Single(export.Documents);
        Assert.Equal("Synthetic text", document.Document.Content);
        Assert.Equal(["Synthetic note"], document.Document.Notes);
        Assert.Equal(7, Assert.Single(document.Document.CustomFields).Field);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic bytes"))), document.OriginalSha256);
        Assert.Single(export.Tags);
        var original = await source.OpenOriginalAsync(1, Ct);
        await using var stream = original.Content;
        Assert.Equal("application/pdf", original.MediaType);
        using var reader = new StreamReader(stream);
        Assert.Equal("synthetic bytes", await reader.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task Excludes_trashed_documents_notes_and_field_values_from_the_active_export()
    {
        using var folder = new TempFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "originals"));
        var manifest = Assert.IsType<JsonArray>(JsonNode.Parse(Manifest));
        manifest.Add(new JsonObject
        {
            ["model"] = "documents.document",
            ["pk"] = 2,
            ["fields"] = new JsonObject { ["deleted_at"] = "2026-01-01T00:00:00Z" },
        });
        foreach (var model in new[] { "note", "customfieldinstance" })
        {
            manifest.Add(new JsonObject
            {
                ["model"] = "documents." + model,
                ["pk"] = 20,
                ["fields"] = new JsonObject { ["document"] = 1, ["deleted_at"] = "2026-01-01T00:00:00Z" },
            });
            manifest.Add(new JsonObject
            {
                ["model"] = "documents." + model,
                ["pk"] = 21,
                ["fields"] = new JsonObject { ["document"] = 2, ["deleted_at"] = null },
            });
        }
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "manifest.json"), manifest.ToJsonString(), Ct);
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "originals", "one.pdf"), "synthetic bytes", Ct);

        var export = (await PaperlessExportSource.ReadAsync(folder.Path, Ct)).Export();

        var document = Assert.Single(export.Documents).Document;
        Assert.Equal(1, document.Id);
        Assert.Equal(["Synthetic note"], document.Notes);
        Assert.Equal(7, Assert.Single(document.CustomFields).Field);
    }

    [Theory]
    [InlineData("../outside.pdf")]
    [InlineData("/tmp/outside.pdf")]
    [InlineData("originals/../outside.pdf")]
    public async Task Refuses_paths_outside_the_export(string path)
    {
        using var folder = new TempFolder();
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "manifest.json"),
            Manifest.Replace("originals/one.pdf", path, StringComparison.Ordinal), Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => PaperlessExportSource.ReadAsync(folder.Path, Ct));
    }

    [Fact]
    public async Task Refuses_an_empty_or_split_manifest()
    {
        using var folder = new TempFolder();
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "manifest.json"), "[]", Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => PaperlessExportSource.ReadAsync(folder.Path, Ct));
    }

    [Fact]
    public async Task Refuses_an_original_that_is_a_symbolic_link()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "This test requires Unix symbolic links.");
        using var folder = new TempFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "originals"));
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "manifest.json"), Manifest, Ct);
        File.CreateSymbolicLink(Path.Combine(folder.Path, "originals", "one.pdf"), Path.Combine(folder.Path, "manifest.json"));

        await Assert.ThrowsAsync<InvalidDataException>(() => PaperlessExportSource.ReadAsync(folder.Path, Ct));
    }
}
