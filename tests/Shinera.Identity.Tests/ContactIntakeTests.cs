using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Server.Contact;
using Xunit;

namespace Shinera.Identity.Tests;

public class ContactIntakeTests
{
    [Fact]
    public void AvailabilityRequiresPlatformHttpsAndDoesNotWrite()
    {
        using var intake = new ContactIntake("example.org", (_, _) => throw new InvalidOperationException());
        var http = Request();
        Assert.True(intake.Available(http.Request));
        Assert.False(intake.Available(Request("tenant.example.org").Request));
        http.Request.Scheme = "http";
        Assert.False(intake.Available(http.Request));
    }

    private static DefaultHttpContext Request(string host = "example.org", string body = "{}")
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.Origin = "https://" + host;
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return http;
    }

    [Fact]
    public async Task RejectsWorkspaceCrossOriginMalformedAndOversizedInputBeforeStorage()
    {
        using var api = new ContactIntake("example.org", (_, _) => throw new InvalidOperationException());
        var cross = Request();
        cross.Request.Headers.Origin = "https://other.example.org";
        Assert.Equal(403, await Status(api, cross));
        Assert.Equal(403, await Status(api, Request("sub.example.org")));
        Assert.Equal(400, await Status(api, Request(body: "{")));
        Assert.Equal(413, await Status(api, Request(body: new string('x', 16385))));
    }

    [Fact]
    public async Task LimitsRequestsByForwardedClientAddress()
    {
        var calls = 0;
        using var api = new ContactIntake("example.org", (_, _) => { calls++; return Task.CompletedTask; });
        for (var i = 0; i < 3; i++)
            Assert.Equal(204, await Status(api, Request()));
        var fourth = Request();
        fourth.Connection.RemoteIpAddress = IPAddress.Loopback.MapToIPv6();
        Assert.Equal(429, await Status(api, fourth));
        Assert.Equal(3, calls);
    }

    private static async Task<int?> Status(ContactIntake api, HttpContext http) =>
        ((IStatusCodeHttpResult)await api.SubmitAsync(http)).StatusCode;
}
