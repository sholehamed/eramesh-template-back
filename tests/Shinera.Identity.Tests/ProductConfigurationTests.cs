using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Server;
using System.Net;
using System.Text.Json;
using Web.Shared.Util;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class ProductConfigurationTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(x => x.Key, x => x.Value)).Build();

    [Fact]
    public void Development_defaults_are_generic_and_production_requires_explicit_settings()
    {
        var local = ProductConfiguration.Read(Config(), true);
        Assert.Equal("eramesh", local.Key);
        Assert.Equal("localhost", local.WorkspaceBaseDomain);
        Assert.Throws<InvalidOperationException>(() => ProductConfiguration.Read(Config(), false));
    }

    [Theory]
    [InlineData("Product:Key", "bad key")]
    [InlineData("Product:DisplayName", "")]
    [InlineData("Tenant:WorkspaceBaseDomain", "https://example.test")]
    [InlineData("Tenant:WorkspaceBaseDomain", "127.0.0.1")]
    [InlineData("Tenant:WorkspaceBaseDomain", "localhost")]
    [InlineData("Product:LogoLight", "//example.test/logo.png")]
    [InlineData("Product:LogoDark", "/assets/../logo.svg")]
    [InlineData("Product:Favicon", "/favicon.js")]
    public void Invalid_settings_fail_fast(string key, string value)
    {
        var entries = new Dictionary<string, string?>
        {
            ["Product:Key"] = "sample",
            ["Product:DisplayName"] = "Sample",
            ["Tenant:WorkspaceBaseDomain"] = "example.test",
            [key] = value
        };
        Assert.Throws<InvalidOperationException>(() =>
            ProductConfiguration.Read(new ConfigurationBuilder().AddInMemoryCollection(entries).Build(), false));
    }

    [Fact]
    public async Task Public_endpoint_exposes_only_the_allowlisted_product_metadata()
    {
        var config = Config(("Product:Key", "sample"), ("Product:DisplayName", "Sample Product"),
            ("Tenant:WorkspaceBaseDomain", "EXAMPLE.TEST."), ("Product:LogoLight", "/brand/light.svg"),
            ("ConnectionStrings:Default", "test-secret-must-not-be-returned"));
        var product = ProductConfiguration.Read(config, false);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(product);
        await using var app = builder.Build();
        app.MapProductConfiguration();
        await app.StartAsync();

        using var response = await app.GetTestClient().GetAsync("/api/public/product");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("test-secret-must-not-be-returned", body);
        using var json = JsonDocument.Parse(body);
        var fields = json.RootElement.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "displayName", "favicon", "key", "logoDark", "logoLight", "workspaceBaseDomain" }, fields);
        Assert.Equal("example.test", json.RootElement.GetProperty("workspaceBaseDomain").GetString());
    }
}
