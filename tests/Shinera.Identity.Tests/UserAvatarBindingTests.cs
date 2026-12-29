using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class UserAvatarBindingTests
{
    [Fact]
    public async Task Avatar_reads_only_the_persisted_tenant_user_binding()
    {
        var current = new TenantContext();
        current.InitializeSystem(Guid.NewGuid(), true);
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new IdentityDbContext(options, current);
        var tenantId = Guid.NewGuid();
        var user = new User(Guid.NewGuid(), tenantId, "sample", "sample@example.test",
            "Sample", "User", UserType.Tenant)
        { ImageId = Guid.NewGuid(), RowVersion = [1], PasswordHash = "fixture-only", NormalizedUserName = "SAMPLE" };
        var system = new User(Guid.NewGuid(), null, "operator", "operator@example.test",
            "Sample", "Operator", UserType.System)
        { ImageId = Guid.NewGuid(), RowVersion = [1], PasswordHash = "fixture-only", NormalizedUserName = "OPERATOR" };
        var empty = new User(Guid.NewGuid(), tenantId, "empty", "empty@example.test",
            "Sample", "Empty", UserType.Tenant)
        { RowVersion = [1], PasswordHash = "fixture-only", NormalizedUserName = "EMPTY" };
        db.Users.AddRange(user, system, empty);
        await db.SaveChangesAsync();

        var endpoint = new Users();
        var media = new RecordingAvatarReader();
        var http = new DefaultHttpContext();
        var result = await endpoint.UserAvatar(current, db, media, user.Id, http, default);
        var file = Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal((user.ImageId!.Value, user.Id, tenantId), Assert.Single(media.Calls));
        Assert.Equal("image/png", file.ContentType);
        Assert.Equal("no-store", http.Response.Headers["Cache-Control"].ToString());
        await file.FileStream.DisposeAsync();

        foreach (var id in new[] { system.Id, empty.Id, Guid.NewGuid(), user.ImageId.Value })
            Assert.IsType<NotFound>(await endpoint.UserAvatar(current, db, media, id, new DefaultHttpContext(), default));
        Assert.Single(media.Calls);

        media.Available = false;
        Assert.IsType<NotFound>(await endpoint.UserAvatar(current, db, media, user.Id, new DefaultHttpContext(), default));
        current.InitializeTenant(user.Id, tenantId, [tenantId], [tenantId], tenantId);
        Assert.IsType<ForbidHttpResult>(await endpoint.UserAvatar(current, db, media, user.Id, new DefaultHttpContext(), default));
        Assert.Equal(2, media.Calls.Count);
    }

    private sealed class RecordingAvatarReader : IUserAvatarMediaReader
    {
        public List<(Guid Media, Guid User, Guid Tenant)> Calls { get; } = [];
        public bool Available { get; set; } = true;
        public Task<UserAvatarMedia?> OpenThumbnailAsync(Guid mediaId, Guid userId, Guid tenantId, CancellationToken cancellationToken)
        {
            Calls.Add((mediaId, userId, tenantId));
            return Task.FromResult<UserAvatarMedia?>(Available
                ? new UserAvatarMedia(new MemoryStream([1]), "image/png") : null);
        }
    }
}
