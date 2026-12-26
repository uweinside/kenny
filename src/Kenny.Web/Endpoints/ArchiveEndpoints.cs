using Kenny.Core.Access;
using Kenny.Core.Archive;
using Kenny.Core.Documents;
using Kenny.Web.Access;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace Kenny.Web.Endpoints;

/// <summary>Serves archive files only after the same document access check used by the archive reader.</summary>
public static class ArchiveEndpoints
{
    public static IEndpointRouteBuilder MapArchiveEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/archive/{id:guid}/assets/{assetId:guid}",
            async Task<IResult> (Guid id, Guid assetId, HttpContext context, DocumentReader reader,
                ArchiveBlobStore blobs, CancellationToken cancellationToken) =>
            {
                var caller = KennyClaims.SignedIn(context.User);
                if (caller is null)
                    return Results.NotFound();
                var asset = await reader.GetAssetAsync(id, assetId, caller, cancellationToken).ConfigureAwait(false);
                if (asset is null)
                    return Results.NotFound();
                var stream = asset.Kind switch
                {
                    DocumentAssetKind.Original => await blobs.OpenOriginalAsync(asset.Sha256, cancellationToken).ConfigureAwait(false),
                    DocumentAssetKind.ArchivePdf or DocumentAssetKind.Preview =>
                        await blobs.OpenDerivativeAsync(asset.Sha256, cancellationToken).ConfigureAwait(false),
                    _ => throw new InvalidDataException("Unknown archive asset kind."),
                };
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.Stream(stream, asset.MediaType, IsInert(asset.MediaType) ? null : $"{assetId:N}", enableRangeProcessing: true);
            });
        app.MapGet("/archive/{id:guid}/assets/{assetId:guid}/thumbnail",
            async Task<IResult> (Guid id, Guid assetId, HttpContext context, DocumentReader reader,
                ArchiveThumbnails thumbnails, CancellationToken cancellationToken) =>
            {
                var caller = KennyClaims.SignedIn(context.User);
                var asset = await reader.GetAssetAsync(id, assetId, caller, cancellationToken).ConfigureAwait(false);
                if (asset is not { Kind: DocumentAssetKind.Preview })
                    return Results.NotFound();
                var image = await thumbnails.GetAsync(asset.Sha256, cancellationToken).ConfigureAwait(false);
                context.Response.Headers.CacheControl = "private, no-store";
                return Results.File(image, "image/jpeg");
            });
        return app;
    }

    // An imported or restored original can be anything, also a web page with scripts. Opened here, it would act as the person
    // who looks at it, so the browser shows only what cannot run and downloads the rest.
    static bool IsInert(string mediaType) => MediaTypeHeaderValue.TryParse(mediaType, out var type)
        && type.MediaType.Value?.ToLowerInvariant() is "application/pdf" or "image/jpeg" or "image/png" or "image/webp" or "image/gif"
            or "image/tiff" or "image/bmp" or "text/plain";
}
