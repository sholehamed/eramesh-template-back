using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Data;

namespace Infrastructure.Shared
{
    public static class DependencyInjection
    {
        public static void AddBaseInfrastructureServices<TDbContext>(this IServiceCollection services,
            IConfiguration configuration, string appName,
            Action<IServiceProvider, DbContextOptionsBuilder>? configureOptions = null,
            string? postgreSqlMigrationsAssembly = null) where TDbContext : DbContext
        {
            var database = DatabaseConfiguration.Read(configuration);
            // The composition root supplies the provider-specific module assembly.
            // Legacy callers without a PostgreSQL migration assembly remain fail-closed.
            if (database.Provider == DatabaseProvider.PostgreSql &&
                string.IsNullOrWhiteSpace(postgreSqlMigrationsAssembly))
                throw new NotSupportedException(
                    "PostgreSql requires an explicit provider-specific migrations assembly.");

            services.AddScoped<ISaveChangesInterceptor, AuditableEntityInterceptor>();
            services.AddScoped<ISaveChangesInterceptor, DispatchDomainEventsInterceptor>();
            services.AddDbContext<TDbContext>((sp, options) =>
            {
                options.AddInterceptors(sp.GetServices<ISaveChangesInterceptor>());
                // FR-18D1: source-owned optional EF query telemetry. Registered
                // by the Host module; no dependency on the Observability project.
                options.AddInterceptors(sp.GetServices<IDbCommandInterceptor>());
                database.ConfigureContext(options, appName, typeof(TDbContext), postgreSqlMigrationsAssembly);
                configureOptions?.Invoke(sp, options);
            });

            services.AddTransient<IDbConnection>(_ => database.CreateConnection());
        }
    }
}
