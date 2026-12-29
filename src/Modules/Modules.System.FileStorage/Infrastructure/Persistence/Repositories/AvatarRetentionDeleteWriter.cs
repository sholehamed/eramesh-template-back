using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

/// <summary>
/// Final relational reclaim only. Host must prove no persisted Identity or
/// product reference and no possible rebind of the terminal ID before calling.
/// The conditional single DELETE cascades variants in the same DB statement.
/// </summary>
public sealed class AvatarRetentionDeleteWriter(AppDbContext db)
{
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);

    public async Task<bool> DeleteAsync(AvatarRetentionCandidateReader.Candidate candidate,
        DateTime releasedOnOrBeforeUtc, CancellationToken ct = default)
    {
        if (releasedOnOrBeforeUtc.Kind != DateTimeKind.Utc ||
            releasedOnOrBeforeUtc > DateTime.UtcNow.Subtract(MinimumAge))
            throw new ArgumentException("Retention cutoff is not old enough or not UTC.", nameof(releasedOnOrBeforeUtc));
        if (candidate.MediaId == Guid.Empty || candidate.OwnerUserId == Guid.Empty ||
            candidate.OwnerTenantId == Guid.Empty || candidate.ReleasedAtUtc.Kind != DateTimeKind.Utc ||
            candidate.ReleasedAtUtc > releasedOnOrBeforeUtc)
            return false;

        // Recheck identity of the candidate and the exact durable terminal
        // marker at deletion. Missing/changed rows are idempotent no-ops.
        return await db.Media.Where(m => m.Id == candidate.MediaId &&
            m.Purpose == MediaPurpose.ProfileAvatar && m.OwnerKind == MediaOwnerKind.TenantUser &&
            m.OwnerUserId == candidate.OwnerUserId && m.OwnerTenantId == candidate.OwnerTenantId &&
            m.MediaType == MediaType.Image && m.ProcessingStatus == MediaProcessingStatus.Ready &&
            m.AvatarReleasedAtUtc == candidate.ReleasedAtUtc &&
            m.AvatarReleasedAtUtc <= releasedOnOrBeforeUtc)
            .ExecuteDeleteAsync(ct) == 1;
    }
}
