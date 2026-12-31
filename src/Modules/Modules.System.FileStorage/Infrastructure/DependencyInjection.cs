using Hangfire;
using Microsoft.EntityFrameworkCore;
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
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
namespace Modules.System.FileStorage.Infrastructure
{
    internal static class DependencyInjection
    {
        public static IServiceCollection AddMediaStorageInfra(this IServiceCollection services, IConfiguration configuration,
            string? postgreSqlMigrationsAssembly, bool prepareSchema)
        {
            var database = DatabaseConfiguration.Read(configuration);
            services.AddBaseInfrastructureServices<AppDbContext>(configuration, "mediastorage",
                postgreSqlMigrationsAssembly: postgreSqlMigrationsAssembly);
            services.AddScoped<IMediaContentReader>(sp => new ProviderMediaContentReader(
                sp.GetRequiredService<AppDbContext>(), () => S3MediaObjectStore.FromConfiguration(configuration)));
            services.AddScoped<IMediaRepository>(sp => new MediaRepository(
                sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IMediaContentReader>()));
            services.AddScoped<IImageProcessor, SkiaSharpImageProcessor>();
            services.AddScoped<IAvatarMediaStore, AvatarMediaStore>();
            services.AddScoped<IAvatarMediaWriter, AvatarMediaWriter>();
            services.AddScoped<IAvatarMediaReleaseWriter, AvatarRetentionReleaseWriter>();
            services.AddScoped<AvatarRetentionCandidateReader>();
            services.AddScoped<AvatarRetentionDeleteWriter>();
            services.AddScoped<IVideoProcessor, FfmpegVideoProcessor>();
            services.AddSingleton<ITempFileWorkspace, TempFileWorkspace>();
            services.AddScoped<IMediaProcessingJob, MediaProcessingJob>();
            services.AddHangfire(config =>
                config.UseStorage(MediaJobStorage.Create(database, prepareSchema)));

            // Scoped factories stay lazy; disabled/queued no-op jobs never
            // resolve an object client or maintenance DbContext.
            services.AddScoped<S3MediaObjectStore>(sp =>
                S3MediaObjectStore.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
            services.AddScoped<MediaObjectOrphanCleanup>(sp => new MediaObjectOrphanCleanup(
                sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<S3MediaObjectStore>()));
            services.AddScoped<MediaObjectOrphanSweep>(sp => new MediaObjectOrphanSweep(
                sp.GetRequiredService<JobStorage>(), sp.GetRequiredService<MediaObjectOrphanCleanup>()));
            if (configuration.GetValue<bool>(AvatarPublicationJob.EnabledKey))
            {
                using var validated = S3MediaObjectStore.FromConfiguration(configuration);
                services.AddScoped<AvatarPublicationQueue>();
            }
            if (configuration.GetValue<bool>(GeneralImagePublicationJob.EnabledKey))
            {
                using var validated = S3MediaObjectStore.FromConfiguration(configuration);
                services.AddScoped<GeneralImagePublicationQueue>();
            }
            services.AddScoped<GeneralImagePublicationJob>();
            services.AddScoped<AvatarPublicationJob>();
            services.AddScoped<MediaObjectOrphanJob>();
            services.AddHangfireServer();
            return services;

        }

        public static async Task VerifyDeployedStorageAsync(this IServiceProvider serviceProvider)
        {
            using var scope = serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var database = DatabaseConfiguration.Read(scope.ServiceProvider.GetRequiredService<IConfiguration>());
            await MigrationLedger.VerifyCurrentAsync(db);
            await db.Database.OpenConnectionAsync();
            try
            {
                await MediaJobStorage.VerifySchemaAsync(db.Database.GetDbConnection(), database.Provider, default);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
            // The Web host configured prepareSchema=false; prove actual access
            // before starting the background worker or HTTP listener.
            _ = serviceProvider.GetRequiredService<JobStorage>().GetMonitoringApi().GetStatistics();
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