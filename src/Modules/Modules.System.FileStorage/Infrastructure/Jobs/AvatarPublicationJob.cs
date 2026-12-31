using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Jobs;

public sealed class AvatarPublicationQueue(IBackgroundJobClient jobs, ILogger<AvatarPublicationQueue> logger)
{
    internal void TryQueue(Guid media, Guid[] binaries, Guid user, Guid tenant)
    {
        try
        {
            jobs.Enqueue<AvatarPublicationJob>(job =>
                job.RunAsync(media, binaries, user, tenant, CancellationToken.None));
        }
        catch (Exception exception)
        {
            // The durable relational upload remains readable even if Hangfire is unavailable.
            logger.LogWarning("Avatar publication was not queued ({FailureType}).", exception.GetType().Name);
        }
    }
}

public sealed class AvatarPublicationJob(IServiceScopeFactory scopes, IConfiguration configuration)
{
    public const string EnabledKey = "FileStorage:ObjectStorage:PublishAvatars:Enabled";

    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(Guid media, Guid[] binaries, Guid user, Guid tenant, CancellationToken ct)
    {
        if (!configuration.GetValue<bool>(EnabledKey)) return;
        var owner = new MediaOwnerScope(user, tenant);
        foreach (var binary in binaries)
        {
            ct.ThrowIfCancellationRequested();
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var executor = new MediaObjectPublicationExecutor(services.GetRequiredService<AppDbContext>(),
                services.GetRequiredService<S3MediaObjectStore>());
            try
            {
                // Released or superseded rows are ineligible, including on retry.
                await executor.PublishAvatarVariantAsync(media, binary, owner, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                // Hangfire persists exceptions. Never persist provider messages or URLs.
                throw new InvalidOperationException($"Avatar publication failed ({exception.GetType().Name}).");
            }
        }
    }
}
