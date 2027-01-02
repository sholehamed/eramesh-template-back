using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Modules.System.Identity.Web.Util;

/// <summary>Product-neutral, explicitly authored public sections. No executable markup, media ID, or product module.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebsiteContent(string Title, string Description,
    string? About = null, string? ContactPhone = null, string? ContactAddress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Sections = null)
{
    // Storage only: this JSON is never embedded in HTML. UTF-16 text remains
    // bounded by the existing 4000-character nullable columns on both engines.
    private static readonly JsonSerializerOptions StorageJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string? Optional(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool ValidText(string? text, int limit, bool multiline = false) =>
        text is null || (text.Length <= limit &&
            !text.Any(c => char.IsControl(c) && !(multiline && (c is '\n' or '\r' or '\t'))));

    public static WebsiteContent? Validate(WebsiteContent? value)
    {
        var title = value?.Title?.Trim() ?? "";
        var description = value?.Description?.Trim() ?? "";
        var about = Optional(value?.About);
        var phone = Optional(value?.ContactPhone);
        var address = Optional(value?.ContactAddress);
        if (title.Length == 0 || !ValidText(title, 100) || !ValidText(description, 400, true) ||
            !ValidText(about, 800, true) || !ValidText(phone, 40) ||
            !ValidText(address, 300, true))
            return null;

        var sections = value?.Sections;
        if (sections is not null && (sections.Length > 2 ||
            sections.Any(key => key is not ("about" or "contact")) ||
            sections.Distinct(StringComparer.Ordinal).Count() != sections.Length))
            return null;

        var content = new WebsiteContent(title, description, about, phone, address, sections);
        return content.Serialize().Length <= 4000 ? content : null;
    }

    public static WebsiteContent? Read(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 4000) return null;
        try { return Validate(JsonSerializer.Deserialize<WebsiteContent>(json)); }
        catch (JsonException) { return null; }
    }

    // Legacy documents show both optional sections; an explicit empty list
    // hides both. Keep hidden values private to the authorized editor.
    public WebsiteContent PublicProjection() => Sections is null ? this : this with
    {
        About = Sections.Contains("about", StringComparer.Ordinal) ? About : null,
        ContactPhone = Sections.Contains("contact", StringComparer.Ordinal) ? ContactPhone : null,
        ContactAddress = Sections.Contains("contact", StringComparer.Ordinal) ? ContactAddress : null
    };

    public string Serialize() => JsonSerializer.Serialize(this, StorageJson);
}
