using Kenny.FakeScanner;
using Microsoft.Extensions.Options;

// A simulated eSCL scanner for tests and local runs (docs/design.md, "Tests").
var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<FakeScannerProfile>(builder.Configuration.GetSection(FakeScannerProfile.Section));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<FakeJobs>();

var app = builder.Build();

const string Xml = "text/xml";

app.MapGet("/eSCL/ScannerCapabilities", (IOptionsSnapshot<FakeScannerProfile> profile) =>
    Results.Content(EsclDocuments.Capabilities(profile.Value), Xml));

app.MapGet("/eSCL/ScannerStatus", (IOptionsSnapshot<FakeScannerProfile> profile, FakeJobs jobs) =>
    Results.Content(EsclDocuments.Status(profile.Value, jobs), Xml));

app.MapPost("/eSCL/ScanJobs", async (HttpRequest request, IOptionsSnapshot<FakeScannerProfile> options, FakeJobs jobs) =>
{
    var profile = options.Value;
    if (profile.Busy || jobs.AnyProcessing)
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    using var reader = new StreamReader(request.Body);
    var job = jobs.Create(await reader.ReadToEndAsync().ConfigureAwait(false), profile);
    if (job is null)
        return Results.BadRequest();
    // Absolute, with the port, as the HP sends it.
    var location = $"{request.Scheme}://{request.Host.Host}:{request.Host.Port ?? (request.IsHttps ? 443 : 80)}/eSCL/ScanJobs/{job.Id}";
    return Results.Created(location, null);
});

app.MapGet("/eSCL/ScanJobs/{id}/NextDocument", (string id, IOptionsSnapshot<FakeScannerProfile> options, FakeJobs jobs, TimeProvider time) =>
{
    var profile = options.Value;
    var job = jobs.Get(id);
    if (job is null)
        return Results.NotFound();
    if (job.State is "Aborted" or "Canceled")
        return Results.StatusCode(StatusCodes.Status410Gone);
    if (job.Delivered >= job.Pages)
    {
        if (job.State == "Processing")
            jobs.Finish(job, "Completed", profile);
        return Results.NotFound();
    }
    if (time.GetUtcNow() < job.ReadyAt)
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    if (job.Feeder && profile.JamAfterPage > 0 && job.Delivered >= profile.JamAfterPage)
    {
        jobs.Jam(job, profile);
        return Results.StatusCode(StatusCodes.Status410Gone);
    }

    job.Delivered++;
    job.ReadyAt = time.GetUtcNow().AddMilliseconds(profile.PageDelayMs);
    return Results.File(FakePages.Jpeg(job.Delivered, job.Resolution, job.ColorMode), "image/jpeg");
});

app.MapDelete("/eSCL/ScanJobs/{id}", (string id, IOptionsSnapshot<FakeScannerProfile> options, FakeJobs jobs) =>
{
    var job = jobs.Get(id);
    if (job is null || job.State != "Processing")
        return Results.NotFound();
    jobs.Finish(job, "Canceled", options.Value);
    return Results.Ok();
});

app.MapGet("/", () => "Kenny fake eSCL scanner. Try /eSCL/ScannerCapabilities.");

await app.RunAsync().ConfigureAwait(false);
