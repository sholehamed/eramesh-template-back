using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Modules.System.Identity.Web.Util;

/// <summary>Bounded raw raster body; no multipart, base64 JSON, filenames or client media IDs.</summary>
public static class TenantAvatarUploadReader
{
    public const int MaxRawBodyBytes = 2 * 1024 * 1024;
    public static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(15);

    public sealed record Upload(int StatusCode, byte[]? Bytes = null, string? ContentType = null,
        string? ExpectedVersion = null);

    // Caller must already hold a trusted admission lease and have verified
    // session/CSRF/live scope. This is not itself an endpoint or authorization.
    public static Task<Upload> ReadAsync(HttpRequest request, int maxBytes, CancellationToken ct)
        => ReadCoreAsync(request, maxBytes, true, ct);

    public static Task<Upload> ReadRasterBodyAsync(HttpRequest request, int maxBytes, CancellationToken ct)
        => ReadCoreAsync(request, maxBytes, false, ct);

    private static async Task<Upload> ReadCoreAsync(HttpRequest request, int maxBytes, bool requireAvatarVersion, CancellationToken ct)
    {
        if (maxBytes <= 0 || maxBytes >= int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        ct.ThrowIfCancellationRequested();

        var mime = request.ContentType?.ToLowerInvariant();
        if (mime is not ("image/jpeg" or "image/png" or "image/webp") ||
            request.Headers.ContainsKey("Content-Encoding"))
            return new(StatusCodes.Status415UnsupportedMediaType);
        var version = ReadVersion(request);
        if (requireAvatarVersion && version is null) return new(StatusCodes.Status400BadRequest);

        var declared = request.ContentLength;
        if (declared > maxBytes) return new(StatusCodes.Status413PayloadTooLarge);
        if (declared is <= 0) return new(StatusCodes.Status400BadRequest);
        var limit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false } && (limit.MaxRequestBodySize is null || limit.MaxRequestBodySize > maxBytes))
            limit.MaxRequestBodySize = maxBytes;

        // Extra sentinel byte detects oversized/chunked or inconsistent bodies
        // even in hosts where the request size feature is absent/read-only.
        var data = new byte[(int)(declared ?? maxBytes) + 1];
        var length = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(BodyTimeout);
        try
        {
            while (length < data.Length)
            {
                var read = await request.Body.ReadAsync(data.AsMemory(length), budget.Token);
                if (read == 0) break;
                length += read;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return new(StatusCodes.Status408RequestTimeout);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is 400 or 413)
        {
            return new(ex.StatusCode);
        }
        ct.ThrowIfCancellationRequested();
        if (budget.IsCancellationRequested) return new(StatusCodes.Status408RequestTimeout);
        if (length > maxBytes) return new(StatusCodes.Status413PayloadTooLarge);
        if (length == 0 || (declared.HasValue && declared.Value != length))
            return new(StatusCodes.Status400BadRequest);

        return new(StatusCodes.Status200OK, data.AsSpan(0, length).ToArray(), mime, version);
    }

    // Strong single If-Match, carrying the existing canonical eight-byte
    // opaque version. Not an authorization token; the writer rechecks it.
    internal static string? ReadVersion(HttpRequest request)
    {
        var header = request.Headers["If-Match"];
        if (header.Count != 1 || header[0] is not { Length: 14 } value ||
            value[0] != '"' || value[^1] != '"') return null;
        var version = value[1..^1];
        Span<byte> bytes = stackalloc byte[8];
        return Convert.TryFromBase64String(version, bytes, out var written) && written == 8 &&
               Convert.ToBase64String(bytes) == version ? version : null;
    }
}
