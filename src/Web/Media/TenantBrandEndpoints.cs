using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.Identity.Web.Util;
using Npgsql;
using SkiaSharp;
using Web.Shared.Util;
using MediaDb = Modules.System.FileStorage.Infrastructure.Persistence.Contexts.AppDbContext;

namespace Server.Media;

public static class TenantBrandEndpoints
{
    public sealed record BrandState(Guid? LogoVersion, Guid? FaviconVersion);
    public sealed record Raster(byte[] Bytes, int Width, int Height);
    private static MediaPurpose? Purpose(string slot) => slot switch
    {
        "logo" => MediaPurpose.TenantLogo, "favicon" => MediaPurpose.TenantFavicon, _ => null
    };

    private static IQueryable<Modules.System.FileStorage.Domain.Entities.Media> Assets(MediaDb db, Guid tenant) =>
        db.Media.Where(m => m.OwnerTenantId == tenant && m.OwnerKind == MediaOwnerKind.TenantBrand &&
            (m.Purpose == MediaPurpose.TenantLogo || m.Purpose == MediaPurpose.TenantFavicon));

    private static async Task<BrandState> State(MediaDb db, Guid tenant, CancellationToken ct)
    {
        var assets = await Assets(db, tenant).AsNoTracking().Select(m => new { m.Id, m.Purpose }).ToListAsync(ct);
        return new(assets.SingleOrDefault(m => m.Purpose == MediaPurpose.TenantLogo)?.Id,
            assets.SingleOrDefault(m => m.Purpose == MediaPurpose.TenantFavicon)?.Id);
    }

    private static Task<Guid?> Resolve(HttpContext http, ProductConfiguration product, IdentityDbContext db, CancellationToken ct)
    {
        var slug = PublicWebsite.WorkspaceSlug(http, product);
        return slug is null ? Task.FromResult<Guid?>(null) : db.Tenants.AsNoTracking()
            .Where(t => t.Slug == slug && t.IsActive && t.Id != DefaultSeedData.MasterTenantId)
            .Select(t => (Guid?)t.Id).SingleOrDefaultAsync(ct);
    }

    public static void Map(WebApplication app)
    {
        const string read = "/api/public/website/brand";
        const string write = "/api/tenant/workspace/business/website/brand/{slot}";
        app.MapGet(read, Read).AllowAnonymous().RequireRateLimiting("public-website").WithTags("Public Website");
        app.MapGet(read + "/{slot}", Image).AllowAnonymous().RequireRateLimiting("public-website").WithTags("Public Website");
        app.MapPut(write, Change).RequireAuthorization().WithTags("Tenant Website");
        app.MapDelete(write, Change).RequireAuthorization().WithTags("Tenant Website");
    }

    public static async Task<IResult> Read(HttpContext http, ProductConfiguration product, IdentityDbContext identity, MediaDb db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var tenant = await Resolve(http, product, identity, ct);
        return tenant is Guid id ? Results.Ok(await State(db, id, ct)) : Results.NotFound();
    }

    public static async Task<IResult> Image(string slot, HttpContext http, ProductConfiguration product, IdentityDbContext identity, MediaDb db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var tenant = await Resolve(http, product, identity, ct);
        var purpose = Purpose(slot);
        if (tenant is not Guid id || purpose is null) return Results.NotFound();
        var bytes = await Assets(db, id).AsNoTracking()
            .Where(m => m.Purpose == purpose && m.ProcessingStatus == MediaProcessingStatus.Ready)
            .SelectMany(m => m.Binaries)
            .Where(b => b.VariantType == MediaVariantType.Optimized &&
                b.StorageProvider == MediaStorageProvider.Relational && b.ContentType == "image/webp" &&
                b.FileSize > 0 && b.FileSize <= 1048576 && b.Data.Length == b.FileSize)
            .Select(b => b.Data).SingleOrDefaultAsync(ct);
        return bytes is null ? Results.NotFound() : Results.File(bytes, "image/webp");
    }

    public static Raster? Normalize(byte[] input, string mime, MediaPurpose purpose)
    {
        if (input.Length is 0 or > TenantAvatarUploadReader.MaxRawBodyBytes ||
            purpose is not (MediaPurpose.TenantLogo or MediaPurpose.TenantFavicon)) return null;
        using var data = SKData.CreateCopy(input);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.FrameCount is < 0 or > 1 ||
            codec.Info.Width is < 1 or > 2048 || codec.Info.Height is < 1 or > 2048) return null;
        var actual = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => "image/jpeg", SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Webp => "image/webp", _ => ""
        };
        if (mime != actual) return null;
        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
        var max = purpose == MediaPurpose.TenantFavicon ? 64 : 512;
        var scale = Math.Min(1d, (double)max / Math.Max(bitmap.Width, bitmap.Height));
        var width = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
        var height = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
        using var resized = bitmap.Resize(new SKImageInfo(width, height), SKSamplingOptions.Default);
        if (resized is null) return null;
        using var output = SKImage.FromBitmap(resized);
        using var encoded = output.Encode(SKEncodedImageFormat.Webp, 90);
        return encoded is null || encoded.Size is <= 0 or > 1048576 ? null : new(encoded.ToArray(), width, height);
    }

    public static async Task<IResult> Change(string slot, HttpContext http, ITenantContext current,
        ProductConfiguration product, IdentityDbContext identity, MediaDb db, IUserAvatarUploadAdmission admission, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var purpose = Purpose(slot);
        if (purpose is null) return Results.NotFound();
        if (!await TenantWebsiteManagement.CanWriteAsync(current, identity, ct) ||
            await Resolve(http, product, identity, ct) is not Guid tenant || tenant != current.ActiveTenantId)
            return Results.StatusCode(403);

        var header = http.Request.Headers["If-Match"];
        if (header.Count != 1 || header[0] is not string match) return Results.BadRequest();
        Guid? expected = null;
        if (match != "\"none\"")
        {
            if (match.Length != 38 || match[0] != '"' || match[^1] != '"' ||
                !Guid.TryParseExact(match[1..^1], "D", out var version) || version == Guid.Empty) return Results.BadRequest();
            expected = version;
        }

        Raster? raster = null;
        using var lease = admission.TryAcquire();
        if (lease.Status != AvatarUploadAdmissionStatus.Granted)
            return Results.StatusCode(lease.Status == AvatarUploadAdmissionStatus.Limited ? 429 : 403);
        if (HttpMethods.IsPut(http.Request.Method))
        {
            var upload = await TenantAvatarUploadReader.ReadRasterBodyAsync(http.Request, TenantAvatarUploadReader.MaxRawBodyBytes, ct);
            if (upload.StatusCode != 200) return Results.StatusCode(upload.StatusCode);
            raster = Normalize(upload.Bytes!, upload.ContentType!, purpose.Value);
            if (raster is null) return Results.BadRequest();
        }
        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (!await TenantWebsiteManagement.CanWriteAsync(current, identity, ct) ||
                    current.ActiveTenantId != tenant || await Resolve(http, product, identity, ct) != tenant) return (IResult)Results.StatusCode(403);
                var existing = await Assets(db, tenant).Include(m => m.Binaries).SingleOrDefaultAsync(m => m.Purpose == purpose, ct);
                if (existing?.Id != expected || existing?.Binaries.Any(b => b.StorageProvider != MediaStorageProvider.Relational) == true)
                    return Results.Conflict();
                if (existing is not null)
                {
                    db.Media.Remove(existing);
                    await db.SaveChangesAsync(ct);
                }
                if (raster is not null)
                {
                    db.Media.Add(Modules.System.FileStorage.Domain.Entities.Media.CreateTenantBrand(Guid.CreateVersion7(),
                        tenant, purpose.Value, raster.Bytes, raster.Width, raster.Height));
                    await db.SaveChangesAsync(ct);
                }
                var state = await State(db, tenant, ct);
                await tx.CommitAsync(ct);
                return Results.Ok(state);
            });
        }
        catch (DbUpdateException) { return Results.Conflict(); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01") { return Results.Conflict(); }
        catch (SqlException e) when (e.Number is 1205 or 3960) { return Results.Conflict(); }
    }
}
