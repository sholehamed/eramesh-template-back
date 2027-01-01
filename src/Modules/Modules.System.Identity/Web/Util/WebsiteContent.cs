using System.Text.Json;
using System.Text.Json.Serialization;

namespace Modules.System.Identity.Web.Util;

/// <summary>First product-neutral section contract. No executable markup, media ID, or product module.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebsiteContent(string Title, string Description)
{
    public static WebsiteContent? Validate(WebsiteContent? value)
    {
        var title = value?.Title?.Trim() ?? "";
        var description = value?.Description?.Trim() ?? "";
        if (title.Length is < 1 or > 100 || description.Length > 400 ||
            title.Any(char.IsControl) || description.Any(char.IsControl))
            return null;
        return new(title, description);
    }

    public static WebsiteContent? Read(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 4000) return null;
        try { return Validate(JsonSerializer.Deserialize<WebsiteContent>(json)); }
        catch (JsonException) { return null; }
    }

    public string Serialize() => JsonSerializer.Serialize(this);
}
