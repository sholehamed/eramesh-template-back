using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

/// <summary>
/// Read-only maintenance inventory; a release marker is required, not simply age
/// or absence of a current profile reference. This is not deletion authority.
/// No route, scheduling or release transition is registered in this increment.
/// </summary>
public sealed class AvatarRetentionCandidateReader(AppDbContext db)
{
    public sealed record Candidate(Guid MediaId, Guid OwnerUserId, Guid OwnerTenantId, DateTime ReleasedAtUtc);
    public const int MaxBatchSize = 100;

    public Task<List<Candidate>> ListAsync(DateTime releasedOnOrBeforeUtc, int limit, CancellationToken ct = default)
    {
        if (releasedOnOrBeforeUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Retention cutoff must be UTC.", nameof(releasedOnOrBeforeUtc));
        if (limit is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit));

        return db.Media.AsNoTracking()
            .Where(m => m.Purpose == MediaPurpose.ProfileAvatar &&
                m.OwnerKind == MediaOwnerKind.TenantUser &&
                m.MediaType == MediaType.Image && m.ProcessingStatus == MediaProcessingStatus.Ready &&
                m.OwnerUserId.HasValue && m.OwnerTenantId.HasValue &&
                m.AvatarReleasedAtUtc.HasValue && m.AvatarReleasedAtUtc.Value <= releasedOnOrBeforeUtc)
            .OrderBy(m => m.AvatarReleasedAtUtc).ThenBy(m => m.Id).Take(limit)
            .Select(m => new Candidate(m.Id, m.OwnerUserId!.Value, m.OwnerTenantId!.Value,
                m.AvatarReleasedAtUtc!.Value)).ToListAsync(ct);
    }
}
