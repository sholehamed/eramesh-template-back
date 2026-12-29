using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Server.Media;
using Xunit;

namespace Foundation.Database.Tests;

public sealed class IdentityMediaOwnerContextTests
{
    [Fact]
    public void Missing_or_empty_actor_has_no_owner()
    {
        var tenant = new TenantContext();
        var context = new IdentityMediaOwnerContext(tenant);
        Assert.Null(context.GetReadOwner());
        Assert.Null(context.GetWriteOwner());
        tenant.InitializeSystem(Guid.Empty, true);
        Assert.Null(context.GetReadOwner());
        Assert.Null(context.GetWriteOwner());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void System_actor_has_exact_personal_owner_not_tenant_bypass(bool superAdmin)
    {
        var tenant = new TenantContext();
        var actor = Guid.NewGuid();
        tenant.InitializeSystem(actor, superAdmin);
        var context = new IdentityMediaOwnerContext(tenant);
        Assert.Equal(new MediaOwnerScope(actor, null), context.GetReadOwner());
        Assert.Equal(new MediaOwnerScope(actor, null), context.GetWriteOwner());

        using (tenant.DisableFilter())
        {
            Assert.Null(context.GetReadOwner());
            Assert.Null(context.GetWriteOwner());
        }
        Assert.Equal(new MediaOwnerScope(actor, null), context.GetReadOwner());
    }

    [Fact]
    public void Tenant_read_and_write_grants_are_distinct_and_active_tenant_cannot_switch()
    {
        var tenant = new TenantContext();
        var actor = Guid.NewGuid();
        var home = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var context = new IdentityMediaOwnerContext(tenant);

        tenant.InitializeTenant(actor, home, [home, foreign], [home, foreign], home);
        Assert.Equal(new MediaOwnerScope(actor, home), context.GetReadOwner());
        Assert.Equal(new MediaOwnerScope(actor, home), context.GetWriteOwner());

        tenant.InitializeTenant(actor, home, [home, foreign], [foreign], home);
        Assert.Equal(new MediaOwnerScope(actor, home), context.GetReadOwner());
        Assert.Null(context.GetWriteOwner());

        tenant.InitializeTenant(actor, home, [foreign], [home], home);
        Assert.Null(context.GetReadOwner());
        Assert.Null(context.GetWriteOwner());

        tenant.InitializeTenant(actor, home, [home, foreign], [home, foreign], foreign);
        Assert.Null(context.GetReadOwner());
        Assert.Null(context.GetWriteOwner());

        tenant.InitializeTenant(actor, Guid.Empty, [Guid.Empty], [Guid.Empty], Guid.Empty);
        Assert.Null(context.GetReadOwner());
        Assert.Null(context.GetWriteOwner());
    }
}
