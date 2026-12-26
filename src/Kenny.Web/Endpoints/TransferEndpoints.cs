using Kenny.Core.Transfer;
using Kenny.Web.Access;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Net.Http.Headers;

namespace Kenny.Web.Endpoints;

/// <summary>
/// Downloads an export and receives an archive in pieces, for administrators only. The service checks the account again,
/// so an ID alone opens nothing.
/// </summary>
public static class TransferEndpoints
{
    /// <summary>Below Kestrel's default request limit, and small enough for any proxy's time limit.</summary>
    public const int PieceBytes = 16 * 1024 * 1024;

    public static IEndpointRouteBuilder MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        var transfer = app.MapGroup("/transfer").RequireAuthorization(policy => policy.RequireRole(KennyClaims.AdminRole));

        // Range requests let the browser continue a download after a dropped connection.
        transfer.MapGet("/exports/{id:guid}", async Task<IResult> (Guid id, HttpContext context, TransferService service, CancellationToken cancellationToken) =>
        {
            if (await service.OpenExportAsync(KennyClaims.SignedIn(context.User), id, cancellationToken).ConfigureAwait(false) is not { } export)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(export.Path, "application/zip", export.Info.FileName, export.Info.Created,
                new EntityTagHeaderValue($"\"{id:N}\""), enableRangeProcessing: true);
        });

        transfer.MapPost("/uploads", async Task<IResult> (UploadRequest request, HttpContext context, TransferService service,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
            await IsForgedAsync(context, antiforgery).ConfigureAwait(false) ? Results.BadRequest()
                : Answer(await service.BeginUploadAsync(KennyClaims.SignedIn(context.User), request.FileName, request.Bytes, request.LastModified,
                    cancellationToken).ConfigureAwait(false)));

        transfer.MapPut("/uploads/{id:guid}", async Task<IResult> (Guid id, long offset, HttpContext context, TransferService service,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
            await IsForgedAsync(context, antiforgery).ConfigureAwait(false) ? Results.BadRequest()
                : Answer(await service.AppendAsync(KennyClaims.SignedIn(context.User), id, offset, context.Request.Body, cancellationToken)
                    .ConfigureAwait(false)));
        return app;
    }

    static IResult Answer(UploadResult result) => result switch
    {
        { Upload: { } upload } => Results.Json(new { id = upload.Id, received = upload.Received, bytes = upload.Bytes, pieceBytes = PieceBytes }),
        { Failure: { } failure } => Results.Json(new { problem = failure.Problem.ToString() }, statusCode: StatusCodes.Status409Conflict),
        _ => Results.Json(new { problem = "Refused" }, statusCode: StatusCodes.Status409Conflict),
    };

    static async Task<bool> IsForgedAsync(HttpContext context, IAntiforgery antiforgery)
    {
        // The script reads JSON and status codes, not the error page.
        if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
            statusCodePages.Enabled = false;
        return !await antiforgery.IsRequestValidAsync(context).ConfigureAwait(false);
    }

    public sealed record UploadRequest(string FileName, long Bytes, long LastModified);
}
