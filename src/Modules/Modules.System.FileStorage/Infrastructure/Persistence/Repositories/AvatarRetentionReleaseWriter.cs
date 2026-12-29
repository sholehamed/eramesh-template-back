using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

/// <summary>Irreversible, exact-owner conditional marker. No byte deletion or tracking.</summary>
public sealed class AvatarRetentionReleaseWriter(AppDbContext db, IMediaOwnerContext owners)
    : IAvatarMediaReleaseWriter
{
    public async Task<bool> MarkReleasedAsync(Guid mediaId, MediaOwnerScope owner, CancellationToken cancellationToken)
    {
        if (mediaId == Guid.Empty || owner.UserId == Guid.Empty ||
            owner.TenantId is not Guid tenant || tenant == Guid.Empty || owners.GetWriteOwner() != owner)
            return false;

        var now = DateTime.UtcNow;
        return await db.Media.Where(m => m.Id == mediaId && m.Purpose == MediaPurpose.ProfileAvatar &&
            m.OwnerKind == MediaOwnerKind.TenantUser && m.OwnerUserId == owner.UserId && m.OwnerTenantId == tenant &&
            m.MediaType == MediaType.Image && m.ProcessingStatus == MediaProcessingStatus.Ready &&
            m.AvatarReleasedAtUtc == null && m.CreatedAt <= now)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.AvatarReleasedAtUtc, (DateTime?)now),
                cancellationToken) == 1;
    }
}
