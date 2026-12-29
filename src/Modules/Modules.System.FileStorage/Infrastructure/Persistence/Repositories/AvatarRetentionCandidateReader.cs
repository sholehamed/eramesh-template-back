using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

/// <summary>
/// Read-only maintenance inventory; a release marker is required, not simply age
/// or absence of a current profile reference. This is not deletion authority.
/// Bounded keyset inventory. No route or scheduler exposes this maintenance path.
/// </summary>
public sealed class AvatarRetentionCandidateReader(AppDbContext db)
{
    public sealed record Candidate(Guid MediaId, Guid OwnerUserId, Guid OwnerTenantId, DateTime ReleasedAtUtc);
    public const int MaxBatchSize = 100;

    public Task<List<Candidate>> ListAsync(DateTime releasedOnOrBeforeUtc, int limit, CancellationToken ct = default)
        => ListAfterAsync(releasedOnOrBeforeUtc, limit, null, ct);

    public async Task<List<Candidate>> ListAfterAsync(DateTime releasedOnOrBeforeUtc, int limit, Candidate? after,
        CancellationToken ct = default)
    {
        if (releasedOnOrBeforeUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Retention cutoff must be UTC.", nameof(releasedOnOrBeforeUtc));
        if (limit is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit));

        var query = db.Media.AsNoTracking()
            .Where(m => m.Purpose == MediaPurpose.ProfileAvatar &&
                m.OwnerKind == MediaOwnerKind.TenantUser &&
                m.MediaType == MediaType.Image && m.ProcessingStatus == MediaProcessingStatus.Ready &&
                m.OwnerUserId.HasValue && m.OwnerTenantId.HasValue &&
                m.AvatarReleasedAtUtc.HasValue && m.AvatarReleasedAtUtc.Value <= releasedOnOrBeforeUtc);
        if (after is not null)
        {
            if (after.ReleasedAtUtc.Kind != DateTimeKind.Utc || after.MediaId == Guid.Empty)
                throw new ArgumentException("Invalid retention cursor.", nameof(after));
            query = query.Where(m => m.AvatarReleasedAtUtc!.Value > after.ReleasedAtUtc ||
                (m.AvatarReleasedAtUtc.Value == after.ReleasedAtUtc && m.Id.CompareTo(after.MediaId) > 0));
        }

        var rows = await query.OrderBy(m => m.AvatarReleasedAtUtc).ThenBy(m => m.Id).Take(limit)
            .Select(m => new Candidate(m.Id, m.OwnerUserId!.Value, m.OwnerTenantId!.Value,
                m.AvatarReleasedAtUtc!.Value)).ToListAsync(ct);
        // SQL Server datetime2 does not preserve Kind; the stored values are UTC.
        return rows.Select(row => row with { ReleasedAtUtc = DateTime.SpecifyKind(row.ReleasedAtUtc, DateTimeKind.Utc) }).ToList();
    }
}
