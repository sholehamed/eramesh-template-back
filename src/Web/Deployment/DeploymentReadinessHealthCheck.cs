using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Modules.System.FileStorage.Infrastructure.Jobs;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Server.Deployment;

/// <summary>Read-only storage readiness; startup remains responsible for bootstrap and cryptography.</summary>
public sealed class DeploymentReadinessHealthCheck(
    IdentityDbContext identity,
    AppDbContext media,
    IConfiguration configuration,
    IHostEnvironment environment) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await MigrationLedger.VerifyCurrentAsync(identity, cancellationToken);
            await MigrationLedger.VerifyCurrentAsync(media, cancellationToken);
            await media.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                await MediaJobStorage.VerifySchemaAsync(media.Database.GetDbConnection(),
                    DatabaseConfiguration.ResolveProvider(configuration), cancellationToken);
            }
            finally
            {
                await media.Database.CloseConnectionAsync();
            }

            // Development may use an in-memory BFF store. Deployed environments
            // must have an explicit relational provider when BFF is enabled.
            if (BffStorageSchema.ReadConfiguration(configuration,
                    requireRelational: !environment.IsDevelopment()) is not null)
                await BffStorageSchema.VerifyConfiguredAsync(configuration, cancellationToken);

            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Do not return or attach provider errors, connection data or credentials.
            return HealthCheckResult.Unhealthy("Required storage is not ready.");
        }
    }
}
