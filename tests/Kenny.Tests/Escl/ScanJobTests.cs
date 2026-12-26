using System.Net;
using ImageMagick;
using Kenny.Core.Configuration;
using Kenny.Core.Escl;

namespace Kenny.Tests.Escl;

public sealed class ScanJobTests
{
    static readonly ScanRequest Glass = new(InputSource.Platen, false, ColorMode.RGB24, 300);
    static readonly ScanRequest DuplexFeeder = new(InputSource.Feeder, true, ColorMode.RGB24, 300);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static FakeScannerFactory Scanner(params (string Key, string Value)[] settings) =>
        new(settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    [Fact]
    public async Task Glass_job_delivers_one_A4_page_at_the_requested_resolution_then_ends()
    {
        await using var scanner = Scanner();
        var client = new EsclClient(scanner.CreateClient());

        var start = await client.StartJobAsync(Glass, Ct);
        Assert.Null(start.Problem);
        Assert.NotNull(start.Job);

        var page = await client.NextDocumentAsync(start.Job, Ct);
        Assert.Equal(NextDocumentKind.Page, page.Kind);
        Assert.Equal("image/jpeg", page.ContentType);
        using (var image = new MagickImage(page.Data!)) // Data is set for every Page.
        {
            Assert.Equal(2480u, image.Width);
            Assert.Equal(3508u, image.Height);
        }

        Assert.Equal(NextDocumentKind.Done, (await client.NextDocumentAsync(start.Job, Ct)).Kind);
    }

    [Fact]
    public async Task Duplex_feeder_job_delivers_two_pages_per_sheet()
    {
        await using var scanner = Scanner(("PagesInFeeder", "2"));
        var client = new EsclClient(scanner.CreateClient());
        var start = await client.StartJobAsync(DuplexFeeder, Ct);

        var pages = 0;
        while ((await client.NextDocumentAsync(start.Job!, Ct)).Kind == NextDocumentKind.Page)
            pages++;

        Assert.Equal(4, pages);
    }

    [Fact]
    public async Task Simplex_feeder_job_delivers_one_page_per_sheet()
    {
        await using var scanner = Scanner(("Duplex", "false"), ("PagesInFeeder", "2"));
        var client = new EsclClient(scanner.CreateClient());
        var request = ScanRequest.For(new PresetOptions { Id = "simplex", Mode = ScanMode.Simplex });
        var xml = request.ToXml();
        Assert.Contains("<pwg:InputSource>Feeder</pwg:InputSource>", xml, StringComparison.Ordinal);
        Assert.Contains("<scan:Duplex>false</scan:Duplex>", xml, StringComparison.Ordinal);
        var start = await client.StartJobAsync(request, Ct);
        Assert.NotNull(start.Job);

        var pages = 0;
        while ((await client.NextDocumentAsync(start.Job, Ct)).Kind == NextDocumentKind.Page)
            pages++;

        Assert.Equal(2, pages);
    }

    [Fact]
    public async Task Empty_feeder_ends_the_job_without_pages()
    {
        await using var scanner = Scanner(("PagesInFeeder", "0"));
        var client = new EsclClient(scanner.CreateClient());

        Assert.Equal(AdfState.Empty, (await client.GetStatusAsync(Ct)).Adf);
        var start = await client.StartJobAsync(DuplexFeeder, Ct);
        Assert.Equal(NextDocumentKind.Done, (await client.NextDocumentAsync(start.Job!, Ct)).Kind);
    }

    [Fact]
    public async Task Paper_jam_ends_the_job_as_gone_and_the_feeder_reports_the_jam()
    {
        await using var scanner = Scanner(("JamAfterPage", "1"));
        var client = new EsclClient(scanner.CreateClient());
        var start = await client.StartJobAsync(DuplexFeeder, Ct);

        Assert.Equal(NextDocumentKind.Page, (await client.NextDocumentAsync(start.Job!, Ct)).Kind);
        Assert.Equal(NextDocumentKind.Gone, (await client.NextDocumentAsync(start.Job!, Ct)).Kind);
        Assert.Equal(AdfState.Jam, (await client.GetStatusAsync(Ct)).Adf);
    }

    [Fact]
    public async Task Busy_scanner_refuses_a_new_job()
    {
        await using var scanner = Scanner(("Busy", "true"));
        var client = new EsclClient(scanner.CreateClient());

        var start = await client.StartJobAsync(Glass, Ct);

        Assert.Equal(ScanStartProblem.Busy, start.Problem);
        Assert.Null(start.Job);
    }

    [Fact]
    public async Task Running_job_makes_the_scanner_busy_until_it_is_cancelled()
    {
        await using var scanner = Scanner();
        var client = new EsclClient(scanner.CreateClient());
        var first = await client.StartJobAsync(Glass, Ct);

        Assert.Equal(ScannerState.Processing, (await client.GetStatusAsync(Ct)).State);
        Assert.Equal(ScanStartProblem.Busy, (await client.StartJobAsync(Glass, Ct)).Problem);

        Assert.True(await client.CancelJobAsync(first.Job!, Ct));
        Assert.Equal(NextDocumentKind.Gone, (await client.NextDocumentAsync(first.Job!, Ct)).Kind);
        Assert.Equal(ScannerState.Idle, (await client.GetStatusAsync(Ct)).State);
        Assert.False(await client.CancelJobAsync(first.Job!, Ct));
    }

    [Fact]
    public async Task Slow_page_is_not_ready_at_first()
    {
        await using var scanner = Scanner(("PageDelayMs", "60000"));
        var client = new EsclClient(scanner.CreateClient());
        var start = await client.StartJobAsync(Glass, Ct);

        Assert.Equal(NextDocumentKind.NotReady, (await client.NextDocumentAsync(start.Job!, Ct)).Kind);
    }

    [Fact]
    public void Glass_request_names_the_platen_and_no_duplex()
    {
        var xml = Glass.ToXml();

        Assert.Contains("<pwg:InputSource>Platen</pwg:InputSource>", xml, StringComparison.Ordinal);
        Assert.Contains("<scan:XResolution>300</scan:XResolution>", xml, StringComparison.Ordinal);
        Assert.Contains("<pwg:Width>2480</pwg:Width>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("Duplex", xml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ScanMode.PageByPage, InputSource.Platen, false)]
    [InlineData(ScanMode.Simplex, InputSource.Feeder, false)]
    [InlineData(ScanMode.Duplex, InputSource.Feeder, true)]
    public void Preset_mode_chooses_source_and_duplex(ScanMode mode, InputSource source, bool duplex)
    {
        var request = ScanRequest.For(new PresetOptions { Id = "p", Label = "P", Mode = mode });

        Assert.Equal(source, request.Source);
        Assert.Equal(duplex, request.Duplex);
    }

    [Theory]
    [InlineData("http://localhost/eSCL/ScanJobs/abc", true)]
    [InlineData("http://localhost:80/eSCL/ScanJobs/abc", true)]
    [InlineData("/eSCL/ScanJobs/abc", true)]
    [InlineData("http://elsewhere.example/eSCL/ScanJobs/abc", false)]
    [InlineData("https://localhost/eSCL/ScanJobs/abc", false)]
    public async Task Job_address_is_accepted_only_on_the_scanner_itself(string location, bool accepted)
    {
        using var http = new HttpClient(new Answer(location)) { BaseAddress = new Uri("http://localhost/") };
        var client = new EsclClient(http);

        var start = await client.StartJobAsync(Glass, Ct);

        Assert.Equal(accepted, start.Job is not null);
        Assert.Equal(accepted ? null : ScanStartProblem.NoJobAddress, start.Problem);
    }

    sealed class Answer(string location) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Created);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        }
    }
}
