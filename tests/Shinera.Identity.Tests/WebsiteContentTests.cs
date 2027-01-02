using Modules.System.Identity.Web.Util;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class WebsiteContentTests
{
    [Fact]
    public void Legacy_hero_and_explicit_optional_sections_round_trip()
    {
        var legacy = WebsiteContent.Read("""{"Title":"Public","Description":"Intro"}""");
        Assert.Equal(new WebsiteContent("Public", "Intro"), legacy);
        var content = WebsiteContent.Validate(new(" Site ", " Intro ", " About\nMore ", " 02112345678 ", " Address "));
        Assert.NotNull(content);
        Assert.Equal("About\nMore", content.About);
        Assert.Equal("02112345678", content.ContactPhone);
        Assert.Equal(content, WebsiteContent.Read(content.Serialize()));
        Assert.Equal(new WebsiteContent("Public", ""), WebsiteContent.Validate(new("Public", "", "  ", "", null)));
    }

    [Fact]
    public void Invalid_or_unknown_content_fails_closed()
    {
        Assert.Null(WebsiteContent.Read("""{"Title":"Public","Description":"Intro","Booking":"enabled"}"""));
        Assert.Null(WebsiteContent.Validate(new("Public", "", new string('x', 801))));
        Assert.Null(WebsiteContent.Validate(new("Public", "", null, "123\n456")));
        Assert.Null(WebsiteContent.Validate(new("Public", "", null, null, "\u0000")));
        var bounded = WebsiteContent.Validate(new(new string('ش', 100), new string('ش', 400),
            new string('ش', 800), new string('ش', 40), new string('ش', 300)));
        Assert.NotNull(bounded);
        Assert.True(bounded.Serialize().Length <= 4000);
    }
    [Fact]
    public void Composition_preserves_order_and_hides_private_fields_on_public_projection()
    {
        var draft = WebsiteContent.Validate(new("Title", "Intro", "Hidden about", "02112345678", "Public address", ["contact"]));
        Assert.NotNull(draft);
        var saved = WebsiteContent.Read(draft.Serialize());
        Assert.NotNull(saved);
        Assert.Equal(new[] { "contact" }, saved.Sections);
        Assert.Equal("Hidden about", saved.About);
        Assert.Null(saved.PublicProjection().About);
        Assert.Equal("02112345678", saved.PublicProjection().ContactPhone);
        var empty = WebsiteContent.Validate(draft with { Sections = [] });
        Assert.NotNull(empty);
        Assert.Empty(empty.Sections!);
        Assert.Null(empty.PublicProjection().ContactPhone);
        Assert.Null(empty.PublicProjection().ContactAddress);
        Assert.Null(WebsiteContent.Validate(draft with { Sections = ["about", "about"] }));
        Assert.Null(WebsiteContent.Validate(draft with { Sections = ["booking"] }));
        Assert.Null(WebsiteContent.Validate(draft with { Sections = ["hero"] }));
        var reordered = WebsiteContent.Read((draft with { Sections = ["contact", "about"] }).Serialize());
        Assert.Equal(new[] { "contact", "about" }, reordered!.Sections);
    }
}
