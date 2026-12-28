using Hangfire;
using Microsoft.EntityFrameworkCore;
using Hangfire.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Infrastructure.Shared;
using Infrastructure.Shared.Persistence;
using Modules.System.FileStorage.Infrastructure.Jobs;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Services;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
namespace Modules.System.FileStorage.Infrastructure
{
    internal static class DependencyInjection
    {
        public static IServiceCollection AddMediaStorageInfra(this IServiceCollection services, IConfiguration configuration,
            string? postgreSqlMigrationsAssembly = null)
        {
            var database = DatabaseConfiguration.Read(configuration);
            services.AddBaseInfrastructureServices<AppDbContext>(configuration, "mediastorage",
                postgreSqlMigrationsAssembly: postgreSqlMigrationsAssembly);
            services.AddScoped<IMediaRepository, MediaRepository>();
            services.AddScoped<IImageProcessor, SkiaSharpImageProcessor>();
            services.AddScoped<IVideoProcessor, FfmpegVideoProcessor>();
            services.AddSingleton<ITempFileWorkspace, TempFileWorkspace>();
            services.AddScoped<IMediaProcessingJob, MediaProcessingJob>();
            services.AddHangfire(config =>
            {
                if (database.Provider == DatabaseProvider.PostgreSql)
                    config.UsePostgreSqlStorage(options =>
                        options.UseNpgsqlConnection(database.GetPostgreSqlConnectionString()));
                else
                    config.UseSqlServerStorage(database.GetSqlServerConnectionString());
            });

            services.AddHangfireServer();
            return services;

        }

        public static IServiceProvider InitilizeDb(this IServiceProvider serviceProvider)
        {
            using var scope = serviceProvider.CreateScope();

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.Migrate();
            return serviceProvider;
        }
    }
}