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
            Action<IServiceProvider, DbContextOptionsBuilder>? configureOptions = null) where TDbContext : DbContext
        {
            var database = DatabaseConfiguration.Read(configuration);
            database.EnsureApplicationSupported();

            services.AddScoped<ISaveChangesInterceptor, AuditableEntityInterceptor>();
            services.AddScoped<ISaveChangesInterceptor, DispatchDomainEventsInterceptor>();
            services.AddDbContext<TDbContext>((sp, options) =>
            {
                options.AddInterceptors(sp.GetServices<ISaveChangesInterceptor>());
                // FR-18D1: source-owned optional EF query telemetry. Registered
                // by the Host module; no dependency on the Observability project.
                options.AddInterceptors(sp.GetServices<IDbCommandInterceptor>());
                database.ConfigureContext(options, appName, typeof(TDbContext));
                configureOptions?.Invoke(sp, options);
            });

            services.AddTransient<IDbConnection>(_ => database.CreateConnection());
        }
    }
}
