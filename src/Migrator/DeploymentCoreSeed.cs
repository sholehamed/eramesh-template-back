using System.Data.Common;
using System.Security.Claims;
using Application.Shared.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Modules.System.Identity;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;

namespace EraMesh.Deployment;

internal static class DeploymentCoreSeed
{
    internal static async Task RunAsync(IConfiguration configuration,
        DbConnection lockedConnection, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        // A deployment command is NEVER a Development/sample seed, even
        // when invoked from a workstation or a misconfigured container.
        services.AddSingleton<IHostEnvironment>(new DeploymentEnvironment());
        services.AddScoped<ICurrentUser>(_ => new BootstrapAuditUser());
        services.AddIdentitySeedServices(configuration, typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        db.Database.SetDbConnection(lockedConnection, contextOwnsConnection: false);
        await DbSeeder.SeedForDeploymentAsync(scope.ServiceProvider, ct);
    }

    private sealed class DeploymentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Foundation.Deployment";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // Existing audit contract uses Guid.Empty for a non-HTTP infrastructure
    // actor; do not invent an authenticated user or an HTTP request.
    private sealed class BootstrapAuditUser : ICurrentUser
    {
        public string UserAgent => "deployment-migrator";
        public string? IpAddress => null;
        public bool IsAuthenticated => false;
        public Guid UserId => Guid.Empty;
        public Guid HomeTenantId => DefaultSeedData.MasterTenantId;
        public string? UserName => null;
        public IEnumerable<Claim> GetClaims() => [];
    }
}
