using Kenny.Core.Configuration;
using Kenny.Core.Jobs;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace Kenny.Web.Endpoints;

/// <summary>Authenticated multi-file PDF intake. Each file is handled independently.</summary>
public static class PdfEndpoints
{
    public static IEndpointRouteBuilder MapPdfEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/pdfs", async (
            HttpContext context,
            PdfIntake intake,
            IOptions<KennyOptions> options,
            IAntiforgery antiforgery,
            CancellationToken cancellationToken) =>
        {
            if (!context.Request.HasFormContentType)
            {
                if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
                    statusCodePages.Enabled = false;
                return Results.BadRequest();
            }
            var form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await antiforgery.ValidateRequestAsync(context).ConfigureAwait(false);
            }
            catch (AntiforgeryValidationException)
            {
                if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
                    statusCodePages.Enabled = false;
                return Results.BadRequest();
            }
            if (context.User.Identity?.Name is not { Length: > 0 } user)
                return Results.Unauthorized();
            var files = form.Files.GetFiles("pdfs");
            var results = new List<object>(files.Count);
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                PdfIntakeResult result;
                if (index >= options.Value.Jobs.PdfMaxFiles)
                {
                    result = new PdfIntakeResult(Path.GetFileName(file.FileName), null, false, PdfIntakeProblem.TooManyFiles);
                }
                else
                {
                    await using var stream = file.OpenReadStream();
                    result = await intake.IntakeAsync(user, file.FileName, file.Length, stream, cancellationToken).ConfigureAwait(false);
                }
                results.Add(new
                {
                    fileName = result.FileName,
                    jobId = result.JobId,
                    exactDuplicate = result.ExactDuplicate,
                    problem = result.Problem?.ToString(),
                });
            }
            return files.Count == 0 ? Results.BadRequest() : Results.Json(results);
        });
        return app;
    }
}
