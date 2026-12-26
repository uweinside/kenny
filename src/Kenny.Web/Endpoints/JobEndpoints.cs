using Kenny.Core.Jobs;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;

namespace Kenny.Web.Endpoints;

/// <summary>
/// HTTP endpoints for jobs: starting one from the home page, and serving page images to the job page.
/// All need a signed-in user (the fallback policy in Program.cs); the job records the Paperless username.
/// </summary>
public static class JobEndpoints
{
    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        // A plain form post keeps the home page static. The antiforgery middleware validates the token; a bad one
        // is answered here with 400, because reading the form afterwards would throw and become a 500.
        // Status-code pages stay off: their re-execution would run the failed antiforgery check again and throw.
        app.MapPost("/jobs", async (HttpContext context, JobRunner runner, CancellationToken cancellationToken) =>
        {
            if (context.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: false } || !context.Request.HasFormContentType)
            {
                if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
                    statusCodePages.Enabled = false;
                return Results.BadRequest();
            }
            if (context.User.Identity?.Name is not { Length: > 0 } user)
                return Results.Unauthorized();
            var form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            var start = await runner.StartAsync(user, form["scanner"].ToString(), form["preset"].ToString(), cancellationToken).ConfigureAwait(false);
            return start.JobId is { } id
                ? Results.Redirect($"/jobs/{id}")
                : Results.Redirect($"/?problem={start.Result}");
        }).WithMetadata(new RequireAntiforgeryTokenAttribute());

        app.MapGet("/continue", async (JobInbox inbox, CancellationToken cancellationToken) =>
        {
            var snapshot = await inbox.GetAsync(cancellationToken).ConfigureAwait(false);
            return Results.Redirect(snapshot.Next is { } next
                ? $"/jobs/{next.Id}"
                : "/inbox/needs-you");
        });

        app.MapGet("/jobs/{id}/pages/{number:int}", (string id, int number, JobFolders folders, HttpContext context) =>
        {
            if (!JobFolders.IsValidId(id) || folders.Page(id, number) is not { } file)
                return Results.NotFound();
            // Document images never go into a shared cache.
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(file, ContentType(file));
        });

        app.MapGet("/jobs/{id}/thumbnails/{number:int}", (string id, int number, CapturePreviews previews, HttpContext context) =>
        {
            if (!JobFolders.IsValidId(id) || previews.Thumbnail(id, number) is not { } image)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(image, "image/jpeg");
        });

        app.MapGet("/jobs/{id}/enhanced/{number:int}", (string id, int number, JobFolders folders, HttpContext context) =>
            JobFile(folders, context, id, JobFolders.EnhancedPage(number)));

        app.MapGet("/jobs/{id}/document.pdf", (string id, JobFolders folders, HttpContext context) =>
            JobFile(folders, context, id, JobFolders.DocumentPdf));

        return app;
    }

    static IResult JobFile(JobFolders folders, HttpContext context, string id, string name)
    {
        if (!JobFolders.IsValidId(id) || !folders.Exists(id, name))
            return Results.NotFound();
        context.Response.Headers.CacheControl = "private, no-store";
        var file = folders.File(id, name);
        return Results.File(file, ContentType(file));
    }

    static string ContentType(string file) => Path.GetExtension(file) switch
    {
        ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };
}
