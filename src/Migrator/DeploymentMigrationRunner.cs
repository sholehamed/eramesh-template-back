using Modules.System.FileStorage.Infrastructure.Jobs;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;

namespace EraMesh.Deployment;

public sealed record DeploymentMigrationResult(int IdentityApplied, int MediaApplied);

/// <summary>Explicit schema or schema-and-core-seed deployment; no HTTP host or workers.</summary>
public static class DeploymentMigrationRunner
{
    public static Task<DeploymentMigrationResult> RunAsync(
        IConfiguration configuration, CancellationToken cancellationToken = default)
        => RunCoreAsync(configuration, bootstrap: false, cancellationToken);

    public static Task<DeploymentMigrationResult> BootstrapAsync(
        IConfiguration configuration, CancellationToken cancellationToken = default)
        => RunCoreAsync(configuration, bootstrap: true, cancellationToken);

    private static async Task<DeploymentMigrationResult> RunCoreAsync(
        IConfiguration configuration, bool bootstrap, CancellationToken cancellationToken)
    {
        if (bootstrap)
            _ = Web.Shared.Util.ProductConfiguration.Read(configuration, development: false);
        if (string.IsNullOrWhiteSpace(configuration["Database:Provider"]))
            throw new InvalidOperationException("Database:Provider is required for the deployment migrator.");
        var database = DatabaseConfiguration.Read(configuration);
        var bff = BffStorageSchema.ReadConfiguration(configuration, requireRelational: true);
        await using var connection = await DeploymentMigrationLock.AcquireAsync(database, cancellationToken);
        // Distinct lock resource: BFF may use the same physical database
        // or a separately provisioned session database.
        await using var bffConnection = bff is { } sessions
            ? await DeploymentMigrationLock.AcquireBffAsync(sessions.Provider, sessions.ConnectionString, cancellationToken)
            : null;

        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var identity = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var media = new AppDbContext(mediaOptions.Options);
        // Keep the session-level lock on the actual EF migration connection.
        identity.Database.SetDbConnection(connection, contextOwnsConnection: false);
        media.Database.SetDbConnection(connection, contextOwnsConnection: false);

        // Validate both ledgers before any schema change. An older image must
        // never claim success against a database with unknown newer migrations.
        await VerifyKnownLedgerAsync(identity, cancellationToken);
        await VerifyKnownLedgerAsync(media, cancellationToken);
        var allowCutover = configuration.GetValue<bool>(
            "Identity:PlatformPermissions:AllowCodeUniquenessMigration");
        await DbSeeder.EnsureDeploymentMigrationAllowedAsync(identity, allowCutover, cancellationToken);

        await DbSeeder.MigrateForStartupAsync(identity, isProduction: true,
            allowCodeUniquenessMigration: allowCutover, ct: cancellationToken);
        await media.Database.MigrateAsync(cancellationToken: cancellationToken);

        await VerifyCurrentLedgerAsync(identity, cancellationToken);
        await VerifyCurrentLedgerAsync(media, cancellationToken);
        if (bffConnection is not null)
            await BffStorageSchema.ApplyAsync(bffConnection, database.Provider, cancellationToken);

        // The pinned Hangfire installer owns its provider-specific DDL and
        // connections. No worker/host starts in the deployment process.
        cancellationToken.ThrowIfCancellationRequested();
        var jobs = MediaJobStorage.Create(database, prepareSchema: true);
        await MediaJobStorage.VerifySchemaAsync(connection, database.Provider, cancellationToken);
        _ = jobs.GetMonitoringApi().GetStatistics();
        cancellationToken.ThrowIfCancellationRequested();

        if (bootstrap)
            await DeploymentCoreSeed.RunAsync(configuration, connection, cancellationToken);

        return new DeploymentMigrationResult(
            (await identity.Database.GetAppliedMigrationsAsync(cancellationToken)).Count(),
            (await media.Database.GetAppliedMigrationsAsync(cancellationToken)).Count());
    }

    private static async Task VerifyKnownLedgerAsync(DbContext db, CancellationToken ct)
    {
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        // An applied history must be a prefix of this assembly, not merely
        // a subset (which could hide a missing earlier migration).
        if (known.Length == 0 ||
            !known.Take(applied.Length).SequenceEqual(applied, StringComparer.Ordinal))
            throw new InvalidOperationException(
                "The database migration ledger does not match the deployed assembly.");
    }

    private static async Task VerifyCurrentLedgerAsync(DbContext db, CancellationToken ct)
    {
        await VerifyKnownLedgerAsync(db, ct);
        if ((await db.Database.GetPendingMigrationsAsync(ct)).Any())
            throw new InvalidOperationException("Deployment migration left pending migrations.");
    }
}
