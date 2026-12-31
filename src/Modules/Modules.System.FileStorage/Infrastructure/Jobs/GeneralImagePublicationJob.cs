using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Jobs;

public sealed class GeneralImagePublicationQueue(IBackgroundJobClient jobs, ILogger<GeneralImagePublicationQueue> logger)
{
    internal void TryQueue(Guid media)
    {
        try
        {
            jobs.Enqueue<GeneralImagePublicationJob>(job => job.RunAsync(media, CancellationToken.None));
        }
        catch (Exception exception)
        {
            logger.LogWarning("General image publication was not queued ({FailureType}).", exception.GetType().Name);
        }
    }
}

public sealed class GeneralImagePublicationJob(IServiceScopeFactory scopes, IConfiguration configuration)
{
    public const string EnabledKey = "FileStorage:ObjectStorage:PublishGeneralImages:Enabled";

    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(Guid media, CancellationToken ct)
    {
        if (!configuration.GetValue<bool>(EnabledKey) || media == Guid.Empty) return;
        try
        {
            List<Candidate> candidates;
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                // Derive the owner and binary IDs from persisted metadata only.
                candidates = await db.MediaBinaries.AsNoTracking().Where(b =>
                    b.MediaId == media && b.Media.Purpose == MediaPurpose.General &&
                    b.Media.MediaType == MediaType.Image && b.Media.ProcessingStatus == MediaProcessingStatus.Ready &&
                    b.Media.OwnerUserId != null && b.Media.OwnerUserId != Guid.Empty &&
                    ((b.Media.OwnerKind == MediaOwnerKind.SystemUser && b.Media.OwnerTenantId == null) ||
                     (b.Media.OwnerKind == MediaOwnerKind.TenantUser && b.Media.OwnerTenantId != null &&
                      b.Media.OwnerTenantId != Guid.Empty)) &&
                    b.Media.AvatarReleasedAtUtc == null &&
                    (b.VariantType == MediaVariantType.Original || b.VariantType == MediaVariantType.Optimized ||
                     b.VariantType == MediaVariantType.Thumbnail))
                    .OrderBy(b => b.Id).Take(4)
                    .Select(b => new Candidate(b.Id, b.Media.OwnerUserId!.Value, b.Media.OwnerTenantId, b.FileSize))
                    .ToListAsync(ct);
            }
            // Unexpected extra variants are not a valid complete image.
            if (candidates.Count > 3) return;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (candidate.Length <= 0 || candidate.Length > MediaObjectCopyExecutor.MaximumCopyBytes) continue;
                using var scope = scopes.CreateScope();
                var services = scope.ServiceProvider;
                var executor = new MediaObjectPublicationExecutor(services.GetRequiredService<AppDbContext>(),
                    services.GetRequiredService<S3MediaObjectStore>());
                await executor.PublishGeneralImageVariantAsync(media, candidate.Id,
                    new MediaOwnerScope(candidate.User, candidate.Tenant), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"General image publication failed ({exception.GetType().Name}).");
        }
    }

    private sealed record Candidate(Guid Id, Guid User, Guid? Tenant, long Length);
}
