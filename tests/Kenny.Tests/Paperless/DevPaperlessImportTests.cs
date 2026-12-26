using System.Text.Json.Nodes;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Paperless;
using Kenny.Tests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kenny.Tests.Paperless;

public sealed class DevPaperlessImportTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Production_admin_can_import_verified_development_export_and_replay_does_not_duplicate()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless { PageSize = 1 };
        var first = fake.AddDocument("Synthetic first");
        first.Content = "Synthetic capybara text";
        var second = fake.AddDocument("Synthetic second");
        second.Original = "synthetic second"u8.ToArray();
        first.Notes.Add("Synthetic note");
        var parent = fake.AddLabel(fake.Tags, "Synthetic parent");
        first.Tags.Add(fake.AddLabel(fake.Tags, "Synthetic child", parent.Id).Id);
        await WriteExportAsync(folder.Path, fake);
        await using var factory = Factory(folder.Path, fake, "Production");
        var accounts = factory.Services.GetRequiredService<AccountService>();
        var admin = (await accounts.CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();

        Assert.Equal(DevPaperlessImportState.Running, await runner.StartAsync(admin, Ct));
        var done = await FinishedAsync(runner, admin);
        Assert.Equal(DevPaperlessImportState.Completed, done.State);
        Assert.Equal(PaperlessImportMode.Exact, done.Result?.Mode);
        Assert.Equal(2, done.Result?.FiledDocuments);
        Assert.True(done.Result?.IsReconciled);
        var matches = await factory.Services.GetRequiredService<DocumentSearch>()
            .SearchAsync(new DocumentSearchRequest { Text = "capybara" }, admin, Ct);
        var hit = Assert.Single(matches);
        var document = await factory.Services.GetRequiredService<DocumentReader>().GetAsync(hit.DocumentId, admin, Ct);
        Assert.NotNull(document?.ImportedContent);
        Assert.Equal(first.Content, document.ImportedContent.Text);
        Assert.Equal(first.Notes, document.ImportedContent.Notes);
        Assert.Null(hit.Match?.PageId);
        var other = (await accounts.CreateAsync("other", null, "synthetic-password-2", false, null, Ct)).Account;
        Assert.NotNull(other);
        Assert.Null(await factory.Services.GetRequiredService<DocumentReader>().GetAsync(hit.DocumentId, other, Ct));
        Assert.Empty(await factory.Services.GetRequiredService<DocumentSearch>()
            .SearchAsync(new DocumentSearchRequest { Text = "capybara" }, other, Ct));

        Assert.Equal(DevPaperlessImportState.Running, await runner.StartAsync(admin, Ct));
        var repeated = await FinishedAsync(runner, admin);
        Assert.Equal(DevPaperlessImportState.Completed, repeated.State);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<KennyDb>>().CreateDbContextAsync(Ct);
        Assert.Equal(2, await db.Documents.CountAsync(Ct));
        Assert.NotNull(repeated.Result);
        Assert.All(repeated.Result.Checkpoints, checkpoint => Assert.Equal(1, checkpoint.Attempts));
    }

    [Fact]
    public async Task A_permission_filtered_api_inventory_stops_before_filing()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        fake.AddDocument("Synthetic visible");
        var hidden = fake.AddDocument("Synthetic hidden");
        await WriteExportAsync(folder.Path, fake);
        fake.HiddenDocuments.Add(hidden.Id);
        await using var factory = Factory(folder.Path, fake);
        var admin = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();

        Assert.Equal(DevPaperlessImportState.Running, await runner.StartAsync(admin, Ct));
        var result = await FinishedAsync(runner, admin);

        Assert.Equal(DevPaperlessImportState.Failed, result.State);
        Assert.Equal(PaperlessProblem.IncompleteInventory, result.CoverageProblem);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<KennyDb>>().CreateDbContextAsync(Ct);
        Assert.Equal(0, await db.Documents.CountAsync(Ct));
    }

    [Theory]
    [InlineData("Development", "https://paperless.home.arpa")]
    [InlineData("Production", "https://paperless.home.arpa")]
    [InlineData("Production", "http://dev.paperless.home.arpa")]
    public async Task Import_is_refused_for_a_different_target(string environment, string target)
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        await using var factory = Factory(folder.Path, fake, environment, target);
        var admin = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();

        Assert.Equal(DevPaperlessImportState.InvalidTarget, await runner.StartAsync(admin, Ct));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Import_refuses_a_non_admin_account()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        await using var factory = Factory(folder.Path, fake);
        var user = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("reader", null, "synthetic-password-1", false, null, Ct)).Account;
        Assert.NotNull(user);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();

        Assert.Equal(DevPaperlessImportState.Unauthorized, await runner.StartAsync(user, Ct));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task An_unavailable_export_is_reported_without_contacting_paperless()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        await using var factory = Factory(folder.Path, fake);
        var admin = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();

        Assert.Equal(DevPaperlessImportState.Running, await runner.StartAsync(admin, Ct));
        var status = await FinishedAsync(runner, admin);

        Assert.Equal(DevPaperlessImportState.Failed, status.State);
        Assert.Equal(DevPaperlessImportFailure.ExportUnavailable, status.Failure);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Shutdown_waits_for_the_import_to_finish()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        fake.AddDocument("Synthetic");
        await WriteExportAsync(folder.Path, fake);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var blocked = 0;
        fake.ChangeResponse = (_, _, _) =>
        {
            if (Interlocked.Exchange(ref blocked, 1) == 0)
            {
                entered.SetResult();
                release.Wait(Ct);
            }
        };
        await using var factory = Factory(folder.Path, fake);
        var admin = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();
        Assert.Equal(DevPaperlessImportState.Running, await runner.StartAsync(admin, Ct));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var stopping = ((IHostedService)runner).StopAsync(Ct);
            Assert.False(stopping.IsCompleted);
            release.Set();
            await stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Reading_the_status_does_not_end_a_run_that_has_not_reached_its_job_yet()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        fake.AddDocument("Synthetic");
        await WriteExportAsync(folder.Path, fake);
        await using var factory = Factory(folder.Path, fake);
        var admin = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();
        // The job row of an earlier run is what a status read finds while the next run is still checking its source.
        await runner.StartAsync(admin, Ct);
        await FinishedAsync(runner, admin);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fake.ChangeResponse = (_, _, _) =>
        {
            entered.TrySetResult();
            release.Wait(Ct);
        };
        try
        {
            Assert.Equal(DevPaperlessImportState.Running, await runner.StartAsync(admin, Ct));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            Assert.Equal(DevPaperlessImportState.Running, (await runner.GetAsync(admin, Ct)).State);
        }
        finally
        {
            release.Set();
        }
        Assert.Equal(DevPaperlessImportState.Completed, (await FinishedAsync(runner, admin)).State);
    }

    [Fact]
    public async Task A_failure_before_the_job_is_not_hidden_by_an_earlier_run()
    {
        using var folder = new TempFolder();
        using var fake = new FakePaperless();
        fake.AddDocument("Synthetic");
        await WriteExportAsync(folder.Path, fake);
        await using var factory = Factory(folder.Path, fake);
        var admin = (await factory.Services.GetRequiredService<AccountService>()
            .CreateAsync("importer", null, "synthetic-password-1", true, null, Ct)).Account;
        Assert.NotNull(admin);
        var runner = factory.Services.GetRequiredService<DevPaperlessImport>();
        await runner.StartAsync(admin, Ct);
        Assert.Equal(DevPaperlessImportState.Completed, (await FinishedAsync(runner, admin)).State);
        File.Delete(Path.Combine(folder.Path, "manifest.json"));

        await runner.StartAsync(admin, Ct);
        await FinishedAsync(runner, admin);

        var status = await runner.GetAsync(admin, Ct);
        Assert.Equal((DevPaperlessImportState.Failed, DevPaperlessImportFailure.ExportUnavailable), (status.State, status.Failure));
    }

    static async Task<DevPaperlessImportStatus> FinishedAsync(DevPaperlessImport runner, SignedInUser admin)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var status = await runner.GetAsync(admin, Ct);
            if (status.State != DevPaperlessImportState.Running)
                return status;
            await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        }
        throw new TimeoutException("The synthetic import did not finish.");
    }

    static KennyWebFactory Factory(string folder, FakePaperless fake, string environment = "Development",
        string target = "https://dev.paperless.home.arpa")
    {
        var settings = new Dictionary<string, string?>
        {
            ["Kenny:Paperless:Url"] = target,
            ["Kenny:Paperless:HostHeader"] = "",
            ["Kenny:Paperless:TokenFile"] = Path.Combine(folder, "token"),
            ["Kenny:DevSupport:PaperlessExportFolder"] = folder,
        };
        return new KennyWebFactory(settings, environment: environment, paperless: fake);
    }

    static async Task WriteExportAsync(string folder, FakePaperless fake)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "token"), FakePaperless.Token, Ct);
        var manifest = new JsonArray();
        foreach (var tag in fake.Tags)
            manifest.Add(new JsonObject
            {
                ["model"] = "documents.tag",
                ["pk"] = tag.Id,
                ["fields"] = new JsonObject { ["name"] = tag.Name, ["tn_parent"] = tag.Parent },
            });
        var noteId = 1;
        foreach (var document in fake.Documents)
        {
            foreach (var note in document.Notes)
                manifest.Add(new JsonObject
                {
                    ["model"] = "documents.note",
                    ["pk"] = noteId++,
                    ["fields"] = new JsonObject { ["document"] = document.Id, ["note"] = note },
                });
            var filename = $"{document.Id}.pdf";
            await File.WriteAllBytesAsync(Path.Combine(folder, filename), document.Original, Ct);
            manifest.Add(new JsonObject
            {
                ["model"] = "documents.document",
                ["pk"] = document.Id,
                ["__exported_file_name__"] = filename,
                ["fields"] = new JsonObject
                {
                    ["title"] = document.Title,
                    ["created"] = document.Created,
                    ["correspondent"] = null,
                    ["document_type"] = null,
                    ["tags"] = new JsonArray(document.Tags.Select(id => (JsonNode)id).ToArray()),
                    ["owner"] = document.Owner,
                    ["storage_path"] = null,
                    ["content"] = document.Content,
                    ["mime_type"] = "application/pdf",
                },
            });
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest.json"), manifest.ToJsonString(), Ct);
    }
}
