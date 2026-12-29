using Infrastructure.Shared.Persistence;
using Modules.System.Identity.Domain.Entities;
using OpenIddict.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

public static class DbSeeder
{
    public static async Task SeedAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();

        // Only the startup seeder can enter this infrastructure-owned bypass.
        // A normal query filter override does NOT authorize writes.
        using var bootstrapWrites = scope.ServiceProvider
            .GetRequiredService<Interceptors.TrustedTenantWriteScope>()
            .BeginBootstrapWrites();

        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        await MigrateForStartupAsync(db, environment.IsProduction(),
            configuration.GetValue<bool>(
                "Identity:PlatformPermissions:AllowCodeUniquenessMigration"));

        var contributors = scope.ServiceProvider.GetServices<ISeedContributor>();

        foreach (var contributor in contributors.OrderBy(x => x.Order))
        {
            await contributor.SeedAsync(scope.ServiceProvider);
        }
    }

    /// <summary>Read-only runtime gate. Do not repair, reactivate or regrant existing records.</summary>
    public static async Task VerifyDeploymentReadyAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var scoped = scope.ServiceProvider;
        var db = scoped.GetRequiredService<IdentityDbContext>();
        await MigrationLedger.VerifyCurrentAsync(db, ct);

        if (!await db.Tenants.IgnoreQueryFilters().AnyAsync(
                x => x.Id == DefaultSeedData.MasterTenantId && x.IsActive, ct) ||
            !await db.Users.AnyAsync(x => x.UserType == UserType.System && x.TenantId == null, ct))
            throw new InvalidOperationException("Required System bootstrap data is missing. Run the approved deployment bootstrap first.");

        var manager = scoped.GetRequiredService<IOpenIddictApplicationManager>();
        // Preserve the native client contract, including revocation, without
        // making startup an implicit OAuth-client migration.
        var native = await manager.FindByClientIdAsync("postman", ct);
        if (native is null)
            throw new InvalidOperationException("The native Identity client is missing. Run the deployment bootstrap first.");
        var descriptor = new OpenIddictApplicationDescriptor();
        await manager.PopulateAsync(descriptor, native, ct);
        if (!descriptor.Permissions.Contains(OpenIddictConstants.Permissions.Endpoints.Revocation))
            throw new InvalidOperationException("The native Identity client requires a reviewed deployment bootstrap.");

        await OpenIddictBffClientSeeder.VerifyAsync(manager,
            scoped.GetRequiredService<IConfiguration>(), scoped.GetRequiredService<IHostEnvironment>(), ct);
    }

    /// <summary>Core seed only, under the infrastructure-owned scope, on a migrated deployed database.</summary>
    public static async Task SeedForDeploymentAsync(IServiceProvider scopedServices, CancellationToken ct = default)
    {
        var environment = scopedServices.GetRequiredService<IHostEnvironment>();
        if (environment.IsDevelopment())
            throw new InvalidOperationException("Deployment bootstrap does not allow Development seed data.");

        var db = scopedServices.GetRequiredService<IdentityDbContext>();
        var configuration = scopedServices.GetRequiredService<IConfiguration>();
        await MigrationLedger.VerifyCurrentAsync(db, ct);

        // Do not report a brand-new installation ready without its initial
        // operator. Existing identities (even disabled) are never re-granted.
        if (!await db.Users.AnyAsync(x => x.UserType == Modules.System.Identity.Domain.Entities.UserType.System, ct) &&
            !configuration.GetValue<bool>("Identity:Bootstrap:InitialSystemAdmin:Enabled"))
            throw new InvalidOperationException("A fresh deployment requires explicitly enabled initial System Admin bootstrap.");

        if (configuration.GetValue<bool>("Identity:Bootstrap:InitialSystemAdmin:Enabled"))
            _ = InitialSystemAdministratorBootstrap.ReadCredentials(configuration);

        using var bootstrapWrites = scopedServices.GetRequiredService<Interceptors.TrustedTenantWriteScope>()
            .BeginBootstrapWrites();
        ct.ThrowIfCancellationRequested();
        await scopedServices.GetRequiredService<DefaultIdentitySeedContributor>().SeedAsync(scopedServices, ct);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Explicit deployment must reach latest schema or stop before writes.</summary>
    public static async Task EnsureDeploymentMigrationAllowedAsync(
        IdentityDbContext db, bool allowCodeUniquenessMigration, CancellationToken ct = default)
    {
        if (!allowCodeUniquenessMigration &&
            !(await db.Database.GetAppliedMigrationsAsync(ct)).Contains(
                PermissionUniquenessMigration.For(db), StringComparer.Ordinal))
            throw new InvalidOperationException(
                "Identity:PlatformPermissions:AllowCodeUniquenessMigration must be explicitly approved before initial deployment migration.");
    }

    /// <summary>
    /// Existing deployments auto-run Identity migrations during API startup.
    /// Never auto-apply the new table-locking, legacy-data-sensitive UNIQUE
    /// Permission Code migration in Production without a reviewed rollout.
    /// Defer at the last approved migration; DO NOT auto-downgrade databases
    /// where the unique index has already been installed.
    /// </summary>
    public static async Task MigrateForStartupAsync(
        IdentityDbContext db, bool isProduction,
        bool allowCodeUniquenessMigration, CancellationToken ct = default)
    {
        var codeUniqueness = PermissionUniquenessMigration.For(db);
        // Each provider has its own migration history and reviewed checkpoint.
        var lastApproved = db.Database.IsSqlServer()
            ? "20261023210000_platformaccessdenialaudit"
            : "20261226212505_InitialIdentity";

        if (isProduction && !allowCodeUniquenessMigration)
        {
            var applied = await db.Database.GetAppliedMigrationsAsync(ct);
            if (!applied.Contains(codeUniqueness, StringComparer.Ordinal))
            {
                // Apply earlier approved migrations, but never auto-apply the
                // schema that can stop startup on dirty historical codes.
                // All later migrations also wait until the reviewed cutover.
                await db.Database.MigrateAsync(lastApproved, ct);
                return;
            }
        }

        await db.Database.MigrateAsync(cancellationToken: ct);
    }
}

public interface ISeedContributor
{
    int Order { get; }
    Task SeedAsync(IServiceProvider serviceProvider);
}
