using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.Identity.Web.Util;
using Xunit;

namespace Shinera.Identity.Tests;

public class ContactInboxAccessTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Denied_context_cannot_reach_storage(bool system, bool superAdmin)
    {
        var http = new DefaultHttpContext();
        var context = new Actor(system, superAdmin);
        Assert.IsType<ForbidHttpResult>(await ContactInbox.ListAsync(http, context, null!, null, null, default));
        Assert.IsType<ForbidHttpResult>(await ContactInbox.DetailAsync(Guid.NewGuid(), http, context, null!, default));
        Assert.Contains("no-store", http.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Rejects_incomplete_cursor_before_storage()
    {
        Assert.True(new SystemFeatureEndpointPermissionRequirement("contact-inbox", ContactInbox.Permission, true).IsRegistered);
        Assert.IsType<BadRequest>(await ContactInbox.ListAsync(new DefaultHttpContext(),
            new Actor(true, true), null!, DateTime.UtcNow, null, default));
    }

    private sealed class Actor(bool system, bool superAdmin) : ITenantContext
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public bool IsSystemContext => system;
        public bool IsSuperAdmin => superAdmin;
        public Guid? HomeTenantId => null;
        public Guid? ActiveTenantId => null;
        public IReadOnlyCollection<Guid> ReadableTenantIds => [];
        public IReadOnlyCollection<Guid> WritableTenantIds => [];
        public bool IsFilterDisabled => false;
        public Guid[] ReadScope => [];
        public void InitializeSystem(Guid userId, bool isSuperAdmin) => throw new NotSupportedException();
        public void InitializeTenant(Guid userId, Guid homeTenantId, Guid[] readable, Guid[] writable, Guid activeTenantId) => throw new NotSupportedException();
        public IDisposable DisableFilter() => throw new NotSupportedException();
    }
}
