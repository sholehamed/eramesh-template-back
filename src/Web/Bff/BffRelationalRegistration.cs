using Infrastructure.Shared.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Modules.System.Bff;

namespace Server.Bff;

/// <summary>Host-owned, explicit provider selection for durable browser sessions.</summary>
public static class BffRelationalRegistration
{
    public static IServiceCollection AddConfiguredBffAtomicTicketStore(
        this IServiceCollection services, IConfiguration configuration)
    {
        var settings = BffStorageSchema.ReadConfiguration(configuration);
        if (settings is null)
            return services;
        if (settings.Value.Provider == DatabaseProvider.SqlServer)
            return services.AddSqlServerBffAtomicTicketStore(configuration);

        var connectionString = settings.Value.ConnectionString;
        services.AddSingleton<PostgreSqlBffAtomicTicketStore>(provider =>
            new PostgreSqlBffAtomicTicketStore(connectionString,
                provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<IBffAtomicTicketStore>(provider =>
            provider.GetRequiredService<PostgreSqlBffAtomicTicketStore>());
        services.AddSingleton<IBffAccountSessionRevoker>(provider =>
            provider.GetRequiredService<PostgreSqlBffAtomicTicketStore>());
        // Separate deployment applies the embedded DDL; runtime checks it.
        services.AddHostedService(_ => new PostgreSqlBffSchemaStartupGuard(connectionString));
        return services;
    }
}
