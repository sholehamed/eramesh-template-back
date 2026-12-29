using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Server.Deployment;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class ReverseProxyConfigurationTests
{
    [Theory]
    [InlineData("10.10.0.7", "10.10.0.7", "https|203.0.113.10|runtime.example.test")]
    [InlineData("10.10.0.7", "::ffff:10.10.0.7", "https|203.0.113.10|runtime.example.test")]
    [InlineData("10.10.0.7", "10.10.0.8", "http|10.10.0.8|runtime.example.test")]
    [InlineData(null, "10.10.0.7", "http|10.10.0.7|runtime.example.test")]
    public async Task Only_approved_immediate_peer_can_forward_scheme_and_client_ip(
        string? knownProxy, string immediatePeer, string expected)
    {
        var config = Config(knownProxy is null ? new Dictionary<string, string?>() :
            new Dictionary<string, string?> { ["ReverseProxy:KnownProxies:0"] = knownProxy });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.Use(next => async context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(immediatePeer);
            await next(context);
        });
        app.UseForwardedHeaders(ReverseProxyConfiguration.Read(config));
        app.MapGet("/probe", (HttpContext context) => Results.Text(
            $"{context.Request.Scheme}|{context.Connection.RemoteIpAddress}|{context.Request.Host.Host}"));

        await app.StartAsync();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/probe");
        request.Headers.Host = "runtime.example.test";
        // Leftmost values may be supplied by a caller; consume only the
        // immediate proxy's rightmost value, never trust forwarded host.
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "192.0.2.50, 203.0.113.10");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "http, https");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "forged.example.test");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal(expected, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("not-an-ip")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("10.10.0.0/24")]
    public void Invalid_proxy_entries_fail_configuration(string value) =>
        Assert.Throws<InvalidOperationException>(() => ReverseProxyConfiguration.Read(
            Config(new Dictionary<string, string?> { ["ReverseProxy:KnownProxies:0"] = value })));

    [Fact]
    public void Scalar_proxy_list_is_not_silently_ignored() =>
        Assert.Throws<InvalidOperationException>(() => ReverseProxyConfiguration.Read(
            Config(new Dictionary<string, string?> { ["ReverseProxy:KnownProxies"] = "10.10.0.7" })));

    [Theory]
    [InlineData("FORWARDEDHEADERS_ENABLED")]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    public void Automatic_trust_all_switch_is_rejected(string key) =>
        Assert.Throws<InvalidOperationException>(() => ReverseProxyConfiguration.Read(
            Config(new Dictionary<string, string?> { [key] = "true" })));

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
