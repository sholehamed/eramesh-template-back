using System.Net.Http.Headers;

namespace Modules.System.FileStorage.Application.Features.UploadMedia;

/// <summary>Temporary memory ceiling for the buffered legacy upload path.
/// Revisit when the storage provider accepts bounded streaming.</summary>
public static class MediaUploadPolicy
{
    public const int MaxFileBytes = 16 * 1024 * 1024;
    public const long MaxRequestBytes = MaxFileBytes + 1024 * 1024L;

    public static bool IsValidLength(long length) => length > 0 && length <= MaxFileBytes;

    public static bool IsValidFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
        name is not ("." or "..") &&
        !name.Any(char.IsControl) &&
        name.IndexOfAny(new[] { '/', '\\', ':', '"', '<', '>', '|', '?', '*' }) < 0 &&
        !name.EndsWith(' ') && !name.EndsWith('.') && Path.GetExtension(name).Length <= 20;

    // A valid media type is metadata only; it is not proof of file content.
    public static bool IsValidContentType(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 150 &&
        !value.Any(char.IsControl) &&
        MediaTypeHeaderValue.TryParse(value, out var parsed) &&
        parsed.MediaType is string mediaType && !mediaType.Contains('*');
}
