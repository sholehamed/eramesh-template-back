using Application.Shared.Abstractions.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Application.Features.UploadMedia;
using Modules.System.FileStorage.Domain.Common;
using Web.Shared.Attributes;
using Web.Shared.Util;

namespace Modules.System.FileStorage.Web.Endpoints;

public class MediaStorage : EndpointGroupBase
{
    public override void Map(WebApplication app)
    {
        app.MapGroup(this)
            .MapFile(Create, "upload", configure: x => x.RequireAuthorization()
                // Override MapFile's generic 500 MiB request ceiling specifically for
                // the existing in-memory upload. Multipart overhead has its own budget.
                .WithMetadata(new RequestSizeLimitAttribute(MediaUploadPolicy.MaxRequestBytes),
                    new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MediaUploadPolicy.MaxFileBytes }))
            .MapGet(Download, "/media/{id:guid}/download/{variant}", configure: x => x.RequireAuthorization())
            .MapGet(Preview, "/media/{id:guid}/preview/{variant}", configure: x => x.RequireAuthorization());
    }

    [Resouce("", "دریافت لیست دسترسی های پکیج")]
    public async Task<Results<Accepted<UploadMediaResponse>, BadRequest<string>, StatusCodeHttpResult>> Create(
        [FromServices] IDispatcher sender,
        [FromServices] IMediaOwnerContext ownerContext,
        IFormFile? file,
        CancellationToken cancellationToken = default)
    {
        if (ownerContext.GetWriteOwner() is not { } owner || owner.UserId == Guid.Empty || owner.TenantId == Guid.Empty)
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
        if (file is null || !MediaUploadPolicy.IsValidLength(file.Length))
            return TypedResults.BadRequest("File must be between 1 byte and 16 MiB.");
        if (!MediaUploadPolicy.IsValidFileName(file.FileName) ||
            !MediaUploadPolicy.IsValidContentType(file.ContentType))
            return TypedResults.BadRequest("Invalid file metadata.");

        // Check the multipart length before allocating; avoid the additional
        // MemoryStream and ToArray copy. A truncated part must not be persisted.
        var data = new byte[(int)file.Length];
        await using var stream = file.OpenReadStream();
        try
        {
            await stream.ReadExactlyAsync(data.AsMemory(), cancellationToken);
        }
        catch (EndOfStreamException)
        {
            return TypedResults.BadRequest("Incomplete file.");
        }

        var command = new UploadMediaCommand(file.FileName, file.ContentType, data);
        var id = await sender.Send(command, cancellationToken);
        return TypedResults.Accepted($"{id}", value: new UploadMediaResponse(id, "Pending"));
    }

    public async Task<IResult> Download(
        Guid id,
        MediaVariantType variant,
        IMediaRepository repository,
        IMediaOwnerContext ownerContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ApplyPrivateHeaders(httpContext);
        var owner = ownerContext.GetReadOwner();
        if (owner is null || !await repository.IsOwnedByAsync(id, owner, cancellationToken))
            return Results.NotFound();

        var result = await repository.OpenDownloadStreamAsync(id, variant, owner, cancellationToken);
        if (result is null)
            return Results.NotFound();

        // Originals may contain active or mislabeled content. Always force a
        // download, without trusting stored MIME or interpolating a raw header.
        httpContext.Response.ContentLength = result.ContentLength;
        var name = MediaUploadPolicy.IsValidFileName(result.FileName) ? result.FileName : "file.bin";
        return Results.File(result.Content, "application/octet-stream",
            fileDownloadName: name, enableRangeProcessing: false);
    }

    public async Task<IResult> Preview(
        Guid id,
        MediaVariantType variant,
        IMediaRepository repository,
        IMediaOwnerContext ownerContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ApplyPrivateHeaders(httpContext);
        var owner = ownerContext.GetReadOwner();
        if (owner is null || !await repository.IsOwnedByAsync(id, owner, cancellationToken))
            return Results.NotFound();

        // Only generated media can be rendered inline; raw uploads must be
        // downloaded. Actual signature/decode validation is a subsequent gate.
        if (variant is not (MediaVariantType.Optimized or MediaVariantType.Thumbnail))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

        var result = await repository.OpenDownloadStreamAsync(id, variant, owner, cancellationToken);
        if (result is null)
            return Results.NotFound();

        var contentType = result.ContentType?.ToLowerInvariant();
        if (contentType is not ("image/jpeg" or "image/png" or "image/webp") &&
            !(variant == MediaVariantType.Optimized && contentType is ("video/mp4" or "video/webm")))
        {
            await result.DisposeAsync();
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        return Results.File(result.Content, contentType,
            enableRangeProcessing: result.Content.CanSeek);
    }

    private static void ApplyPrivateHeaders(HttpContext context)
    {
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    public record UploadMediaResponse(Guid MediaId, string Status);
}
