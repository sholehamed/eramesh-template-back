using System.Text.Json;
using Modules.System.Identity.Web.Endpoints;
using Xunit;

public sealed class SystemSelfNameTests
{
    [Theory]
    [InlineData("userId")]
    [InlineData("tenantId")]
    [InlineData("email")]
    [InlineData("role")]
    [InlineData("isActive")]
    public void Rejects_fields_outside_names_and_version(string key)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string> {
            ["firstName"] = "One", ["lastName"] = "Two", ["expectedVersion"] = "v1", [key] = "other"
        });
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SystemProfile.NameRequest>(
            json, JsonSerializerOptions.Web));
    }
}
