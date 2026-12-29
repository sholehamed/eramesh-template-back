using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Modules.System.FileStorage.Application;
using Modules.System.FileStorage.Infrastructure;
using Web.Shared;
using Web.Shared.Util;
namespace Modules.System.FileStorage
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddMediaStorage(this IServiceCollection services, IConfiguration configuration,
            string? postgreSqlMigrationsAssembly = null, bool prepareSchema = false)
        {
            services.AddMediaStorageInfra(configuration, postgreSqlMigrationsAssembly, prepareSchema);
            services.AddMediaStorageAppServices();
            services.AddBaseApiServices();
            return services;
        }
        public static WebApplication UseMediaStorage(this WebApplication app, IConfiguration configuration)
        {
            if (app.Environment.IsDevelopment())
                app.Services.InitilizeDb();
            else
                app.Services.VerifyDeployedStorageAsync().GetAwaiter().GetResult();
            app.UseStaticFiles();
            app.MapFallbackToFile("index.html");
            // Hangfire exposes job payloads and administrative mutations. Keep
            // it off deployed hosts; even local development retains Hangfire's
            // standard local-request authorization rather than bypassing it.
            if (app.Environment.IsDevelopment())
                app.MapHangfireDashboard("/hangfire");
            app.MapEndpoints($"{ApiRoutePrefix.Resolve(configuration)}System/MediaStorage");
            return app;
        }
    }
}
