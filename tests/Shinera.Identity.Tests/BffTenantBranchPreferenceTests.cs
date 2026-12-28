using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Server.Bff;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class BffTenantBranchPreferenceTests
{
    [Fact]
    public void Protected_preference_is_host_account_tenant_and_ticket_bound_not_an_authority()
    {
        var protection = new EphemeralDataProtectionProvider();
        var actor = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var issued = new DefaultHttpContext();
        issued.Request.Host = new HostString("one.example.test");
        var selection = new BffTenantBranchPreference(issued, protection, actor, tenant, "ticket-one");
        selection.Write(branch);
        var set = Assert.Single(issued.Response.Headers.SetCookie.ToArray())!;
        Assert.Contains("secure", set, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", set, StringComparison.OrdinalIgnoreCase);
        var pair = set.Split(';')[0];

        Guid? Read(Guid subject, Guid home, string binding, string host, string cookie)
        {
            var http = new DefaultHttpContext();
            http.Request.Host = new HostString(host);
            http.Request.Headers.Cookie = cookie;
            return new BffTenantBranchPreference(http, protection, subject, home, binding).Read();
        }
        Assert.Equal(branch, Read(actor, tenant, "ticket-one", "one.example.test", pair));
        Assert.Null(Read(actor, tenant, "ticket-two", "one.example.test", pair));
        Assert.Null(Read(Guid.NewGuid(), tenant, "ticket-one", "one.example.test", pair));
        Assert.Null(Read(actor, Guid.NewGuid(), "ticket-one", "one.example.test", pair));
        Assert.Null(Read(actor, tenant, "ticket-one", "two.example.test", pair));
        Assert.Null(Read(actor, tenant, "ticket-one", "one.example.test", BffTenantBranchPreference.CookieName + "=forged"));
    }
}
