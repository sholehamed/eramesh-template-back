using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Endpoints;
using Web.Shared.Util;
using Modules.System.Identity.Web.Util;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Bff_callback_registry_reads_committed_active_workspaces_on_both_providers()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(Guid.Empty, Guid.Empty)));
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Bff:Enabled"] = "true",
                ["Tenant:WorkspaceBaseDomain"] = "example.test",
                ["Identity:Bff:SystemHosts:0"] = "ops.example.test"
            }).Build();
            var catalog = new TenantBffCallbackCatalog(db, config);
            const string callback = "https://demo-one.example.test/signin-oidc";
            Assert.False(await catalog.IsRegisteredAsync(callback));
            var demo = new Tenant { Name = "Demo", Slug = "demo-one", Domain = "outside.test" };
            db.Tenants.AddRange(demo,
                DefaultSeedData.CreateMasterTenant(new ProductConfiguration("sample", "Sample", "example.test", null, null, null), true),
                new Tenant { Name = "Disabled", Slug = "demo-off", IsActive = false },
                new Tenant { Name = "Reserved", Slug = "identity" },
                new Tenant { Name = "System host", Slug = "ops" });
            Assert.False(await catalog.IsRegisteredAsync(callback));
            await db.SaveChangesAsync();
            Assert.True(await catalog.IsRegisteredAsync(callback));

            foreach (var invalid in new[]
            {
                "http://demo-one.example.test/signin-oidc",
                "https://demo-one.example.test:443/signin-oidc",
                "https://DEMO-ONE.example.test/signin-oidc",
                "https://demo-one.example.test./signin-oidc",
                "https://demo-one.example.test/signin-oidc?x=1",
                "https://demo-one.example.test/signin-oidc#x",
                "https://demo-one.example.test/other",
                "https://demo-one.example.test/a/../signin-oidc",
                "https://a.demo-one.example.test/signin-oidc",
                "https://demo-one.example.test.evil.test/signin-oidc",
                "https://outside.test/signin-oidc",
                "https://sample.example.test/signin-oidc",
                "https://identity.example.test/signin-oidc",
                "https://ops.example.test/signin-oidc",
                "https://demo-off.example.test/signin-oidc",
                "https://missing.example.test/signin-oidc"
            })
                Assert.False(await catalog.IsRegisteredAsync(invalid), invalid);

            demo.IsActive = false;
            await db.SaveChangesAsync();
            Assert.False(await catalog.IsRegisteredAsync(callback));
            demo.IsActive = true;
            await db.SaveChangesAsync();
            config["Identity:Bff:Enabled"] = "false";
            Assert.False(await catalog.IsRegisteredAsync(callback));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Public_website_resolves_only_active_workspace_on_configured_host()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(Guid.Empty, Guid.Empty)));
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            var product = new ProductConfiguration("sample", "Sample", "example.test", null, null, null);
            db.Tenants.AddRange(
                DefaultSeedData.CreateMasterTenant(product, true),
                new Tenant { Name = "Private name", Slug = "demo-one", Domain = "outside.test" },
                new Tenant { Name = "Disabled", Slug = "demo-off", IsActive = false },
                new Tenant { Name = "Reserved", Slug = "identity" });
            await db.SaveChangesAsync();

            foreach (var (host, status, state) in new (string, int, string)[]
            {
                ("example.test", 200, "platform"),
                ("www.example.test", 200, "platform"),
                ("DEMO-ONE.example.test:443", 200, "unpublished"),
                ("sample.example.test", 404, "not_found"),
                ("demo-off.example.test", 404, "not_found"),
                ("missing.example.test", 404, "not_found"),
                ("identity.example.test", 404, "not_found"),
                ("a.demo-one.example.test", 404, "not_found"),
                ("outside.test", 404, "not_found"),
                ("demo-one.example.test.evil.test", 404, "not_found")
            })
            {
                var http = new DefaultHttpContext();
                http.Request.Host = new HostString(host);
                http.Request.Headers["X-Tenant-Domain"] = "demo-one.example.test";
                http.Request.QueryString = new QueryString("?slug=demo-one");
                var result = await PublicWebsite.Get(http, product, db, CancellationToken.None);
                Assert.Equal(status, ((IStatusCodeHttpResult)result).StatusCode);
                Assert.Equal(new PublicWebsite.WebsiteState(state), ((IValueHttpResult)result).Value);
                Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
            }
            var demo = await db.Tenants.SingleAsync(t => t.Slug == "demo-one");
            demo.PublicWebsiteDraft = new WebsiteContent("Secret draft", "Not public", "Private draft about", "private draft phone").Serialize();
            await db.SaveChangesAsync();
            var request = new DefaultHttpContext();
            request.Request.Host = new HostString("demo-one.example.test");
            var draftOnly = await PublicWebsite.Get(request, product, db, default);
            Assert.Equal(new PublicWebsite.WebsiteState("unpublished"), ((IValueHttpResult)draftOnly).Value);
            var content = new WebsiteContent("Public title", "Public description", "Public about", "02112345678", "Public address");
            demo.PublicWebsitePublished = content.Serialize();
            await db.SaveChangesAsync();
            var published = await PublicWebsite.Get(request, product, db, default);
            Assert.Equal(new PublicWebsite.WebsiteState("published", content), ((IValueHttpResult)published).Value);
            demo.PublicWebsitePublished = (content with { Sections = ["about"] }).Serialize();
            await db.SaveChangesAsync();
            var filtered = await PublicWebsite.Get(request, product, db, default);
            var publicContent = Assert.IsType<PublicWebsite.WebsiteState>(((IValueHttpResult)filtered).Value).Content!;
            Assert.Equal(new[] { "about" }, publicContent.Sections);
            Assert.Equal("Public about", publicContent.About);
            Assert.Null(publicContent.ContactPhone);
            Assert.Null(publicContent.ContactAddress);
            Assert.Equal("02112345678", WebsiteContent.Read(demo.PublicWebsitePublished)!.ContactPhone);
            demo.IsActive = false;
            await db.SaveChangesAsync();
            Assert.Equal(404, ((IStatusCodeHttpResult)await PublicWebsite.Get(request, product, db, default)).StatusCode);
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
