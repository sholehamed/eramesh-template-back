using Infrastructure.Shared.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Modules.System.Bff;
using Npgsql;

namespace Server.Bff;

/// <summary>Host-owned, explicit provider selection for durable browser sessions.</summary>
public static class BffRelationalRegistration
{
    public static IServiceCollection AddConfiguredBffAtomicTicketStore(
        this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Identity:Bff:Enabled"))
            return services;

        var sqlServer = configuration.GetValue<bool>("Identity:Bff:SqlServer:Enabled");
        var postgres = configuration.GetValue<bool>("Identity:Bff:PostgreSql:Enabled");
        if (sqlServer && postgres)
            throw new InvalidOperationException("Enable only one BFF relational session provider.");

        // Preserve the existing Development fallback and the BFF module's
        // fail-closed non-Development check when neither store is selected.
        if (!sqlServer && !postgres)
            return services;

        var databaseProvider = DatabaseConfiguration.ResolveProvider(configuration);
        if ((sqlServer && databaseProvider != DatabaseProvider.SqlServer) ||
            (postgres && databaseProvider != DatabaseProvider.PostgreSql))
            throw new InvalidOperationException(
                "The explicitly enabled BFF session provider must match Database:Provider.");

        if (sqlServer)
            return services.AddSqlServerBffAtomicTicketStore(configuration);

        // No implicit Application connection fallback. Operators may give
        // the session runtime a separate least-privilege database login.
        var raw = configuration.GetConnectionString("BffSessions");
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "ConnectionStrings:BffSessions is required for PostgreSQL-backed BFF sessions.");
        NpgsqlConnectionStringBuilder parsed;
        try
        {
            parsed = new NpgsqlConnectionStringBuilder(raw);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException(
                "ConnectionStrings:BffSessions is not a valid PostgreSQL connection string.");
        }
        if (string.IsNullOrWhiteSpace(parsed.Host) || string.IsNullOrWhiteSpace(parsed.Database))
            throw new InvalidOperationException(
                "ConnectionStrings:BffSessions requires a PostgreSQL host and database.");

        var connectionString = parsed.ConnectionString;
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
