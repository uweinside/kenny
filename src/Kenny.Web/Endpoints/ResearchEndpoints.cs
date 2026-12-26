using Kenny.Core.Research;
using Kenny.Web.Access;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kenny.Web.Endpoints;

/// <summary>Downloads and exports only the persisted, accessible research selection.</summary>
public static class ResearchEndpoints
{
    public static IEndpointRouteBuilder MapResearchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/research/selection.json", GetExportAsync);
        app.MapGet("/research/selection.zip", GetDownloadAsync);
        return app;
    }

    static async Task<IResult> GetExportAsync(
        HttpContext context, ResearchWorkspaceService workspace, Messages messages, CancellationToken cancellationToken)
    {
        var result = await workspace.ExportAsync(KennyClaims.SignedIn(context.User), cancellationToken).ConfigureAwait(false);
        return File(result, context, messages, "application/json", "kenny-research-selection.json");
    }

    static async Task<IResult> GetDownloadAsync(
        HttpContext context, ResearchWorkspaceService workspace, Messages messages, CancellationToken cancellationToken)
    {
        var result = await workspace.DownloadAsync(KennyClaims.SignedIn(context.User), cancellationToken).ConfigureAwait(false);
        return File(result, context, messages, "application/zip", "kenny-research-selection.zip");
    }

    static IResult File(ResearchSelectionResult? result, HttpContext context, Messages messages, string mediaType, string fileName)
    {
        if (result is null)
            return Results.NotFound();
        if (result.Status == ResearchSelectionStatus.SelectionChanged)
            return Results.Problem(
                messages["Research.SelectionChanged"],
                statusCode: StatusCodes.Status409Conflict);
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.File(result.Content, mediaType, fileName);
    }
}
