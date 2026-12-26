using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kenny.Core.Jobs;
using Kenny.Tests.Jobs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed partial class PdfIntakeTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Pdf_selection_does_not_use_native_required_file_validation()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        var form = Regex.Match(home, "<form id=\"pdf-intake\"[^>]*>").Groups[0].Value;
        var input = Regex.Match(home, "<input class=\"sr-only\" type=\"file\"[^>]*>").Groups[0].Value;
        Assert.Contains("novalidate", form, StringComparison.Ordinal);
        Assert.DoesNotContain("required", input, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Multipart_pdf_intake_returns_a_result_for_each_file()
    {
        Tools.SkipUnlessPdfToolsAreInstalled();
        var settings = new Dictionary<string, string?>
        {
            ["Kenny:Mistral:DailyLimitUsd"] = "0",
            ["Kenny:Scanners:0:Name"] = "Test scanner",
            ["Kenny:Scanners:0:Url"] = "http://fake-scanner",
        };
        await using var app = new KennyWebFactory(settings);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        using var form = new MultipartFormDataContent();
        var antiforgery = WebUtility.HtmlDecode(AntiforgeryField().Match(home).Groups[1].Value);
        form.Add(new StringContent(antiforgery), "__RequestVerificationToken");
        client.DefaultRequestHeaders.Add("RequestVerificationToken", antiforgery);
        form.Add(new ByteArrayContent(SyntheticPdf.Text("Ein vollständiges synthetisches PDF mit wiederverwendbarer Textschicht.")),
            "pdfs", "good.pdf");
        form.Add(new ByteArrayContent("%PDF broken"u8.ToArray()), "pdfs", "broken.pdf");
        form.Add(new ByteArrayContent(SyntheticPdf.Text("Ein vollständiges synthetisches PDF mit wiederverwendbarer Textschicht.")),
            "pdfs", "copy.pdf");

        using var response = await client.PostAsync(new Uri("/pdfs", UriKind.Relative), form, Ct);

        var responseText = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, responseText);
        using var json = JsonDocument.Parse(responseText);
        var results = json.RootElement.EnumerateArray().ToList();
        Assert.Equal(["good.pdf", "broken.pdf", "copy.pdf"], results.Select(r => r.GetProperty("fileName").GetString()));
        Assert.NotEqual(JsonValueKind.Null, results[0].GetProperty("jobId").ValueKind);
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("jobId").ValueKind);
        Assert.Equal("InvalidPdf", results[1].GetProperty("problem").GetString());
        Assert.True(results[2].GetProperty("exactDuplicate").GetBoolean());
        var jobs = await app.Services.GetRequiredService<JobStore>().ListOpenAsync(Ct);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Equal(TestUser.Username, job.User));
    }

    [Fact]
    public async Task Pdf_intake_without_antiforgery_is_refused()
    {
        await using var app = new KennyWebFactory(new Dictionary<string, string?>());
        using var client = app.CreateClient();
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent([]), "pdfs", "empty.pdf" },
        };

        using var response = await client.PostAsync(new Uri("/pdfs", UriKind.Relative), form, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryField();
}
