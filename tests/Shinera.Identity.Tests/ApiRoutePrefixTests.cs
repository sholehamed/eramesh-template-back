using Microsoft.Extensions.Configuration;
using Web.Shared.Util;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class ApiRoutePrefixTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("api")]
    [InlineData("api/")]
    [InlineData("/api")]
    [InlineData("/api/")]
    public void Default_and_legacy_spellings_share_one_prefix(string? value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            value is null ? new Dictionary<string, string?>() :
                new Dictionary<string, string?> { ["BackendPrefix"] = value }).Build();

        Assert.Equal("api/", ApiRoutePrefix.Resolve(config));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("custom/")]
    [InlineData("//api/")]
    [InlineData("https://example.test/api/")]
    public void Wrong_prefix_fails_instead_of_splitting_api_and_authentication(string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["BackendPrefix"] = value }).Build();

        Assert.Throws<InvalidOperationException>(() => ApiRoutePrefix.Resolve(config));
    }
}
