using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Util;
using Server.Media;
using SkiaSharp;
using Web.Shared.Util;
using Xunit;
using BrandMedia = Modules.System.FileStorage.Domain.Entities.Media;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Tenant_brand_slots_are_unique_host_bound_and_not_user_owned()
    {
        var database = CreateDisposableDatabase();
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        identityOptions.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(Guid.Empty, Guid.Empty)));
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var identity = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var db = new AppDbContext(mediaOptions.Options);
        try
        {
            await identity.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            var product = new ProductConfiguration("sample", "Sample", "example.test", null, null, null);
            var first = new Tenant { Name = "First", Slug = "demo-one" };
            var second = new Tenant { Name = "Second", Slug = "demo-two" };
            identity.Tenants.AddRange(DefaultSeedData.CreateMasterTenant(product, true), first, second);
            await identity.SaveChangesAsync();
            var input = CreateAvatarFixture(640, 480, SKEncodedImageFormat.Png);
            Assert.Null(TenantBrandEndpoints.Normalize(input, "image/jpeg", MediaPurpose.TenantLogo));
            var logo = Assert.IsType<TenantBrandEndpoints.Raster>(TenantBrandEndpoints.Normalize(input, "image/png", MediaPurpose.TenantLogo));
            var favicon = Assert.IsType<TenantBrandEndpoints.Raster>(TenantBrandEndpoints.Normalize(input, "image/png", MediaPurpose.TenantFavicon));
            Assert.Equal(512, logo.Width);
            Assert.Equal(64, favicon.Width);
            var asset = BrandMedia.CreateTenantBrand(Guid.NewGuid(), first.Id, MediaPurpose.TenantLogo, logo.Bytes, logo.Width, logo.Height);
            Assert.False(asset.IsOwnedBy(Guid.NewGuid(), first.Id));
            db.Media.Add(asset);
            db.Media.Add(BrandMedia.CreateTenantBrand(Guid.NewGuid(), first.Id, MediaPurpose.TenantFavicon, favicon.Bytes, favicon.Width, favicon.Height));
            await db.SaveChangesAsync();

            var request = new DefaultHttpContext();
            request.Request.Host = new HostString("demo-one.example.test");
            var state = await TenantBrandEndpoints.Read(request, product, identity, db, default);
            Assert.Equal(asset.Id, Assert.IsType<TenantBrandEndpoints.BrandState>(((IValueHttpResult)state).Value).LogoVersion);
            Assert.IsAssignableFrom<IFileHttpResult>(await TenantBrandEndpoints.Image("logo", request, product, identity, db, default));
            request.Request.Host = new HostString("demo-two.example.test");
            request.Request.QueryString = new QueryString("?id=" + asset.Id);
            Assert.Equal(404, ((IStatusCodeHttpResult)await TenantBrandEndpoints.Image("logo", request, product, identity, db, default)).StatusCode);
            request.Request.Host = new HostString("example.test");
            Assert.Equal(404, ((IStatusCodeHttpResult)await TenantBrandEndpoints.Read(request, product, identity, db, default)).StatusCode);
            db.Media.Add(BrandMedia.CreateTenantBrand(Guid.NewGuid(), first.Id, MediaPurpose.TenantLogo, logo.Bytes, logo.Width, logo.Height));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            identity.ChangeTracker.Clear();
            await identity.Database.EnsureDeletedAsync();
        }
    }
}
