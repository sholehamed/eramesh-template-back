using System.Data;
using Application.Shared.Exceptions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Npgsql;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

/// <summary>
/// One provider-safe serializable inventory check and insert of a complete
/// dedicated avatar. Counts ALL stored dedicated records including released,
/// unbound and uncertain commits; no capacity is recovered until physical deletion.
/// </summary>
public sealed class AvatarMediaStore(AppDbContext db, IMediaOwnerContext owners) : IAvatarMediaStore
{
    private Guid RequireOwner(MediaOwnerScope owner)
    {
        if (owner.UserId == Guid.Empty || owner.TenantId is not Guid tenant ||
            tenant == Guid.Empty || owners.GetWriteOwner() != owner)
            throw new ForbiddenAccessException();
        return tenant;
    }

    public async Task CheckCapacityAsync(MediaOwnerScope owner, CancellationToken cancellationToken)
    {
        var tenant = RequireOwner(owner);
        var inventory = db.Media.AsNoTracking().Where(m => m.Purpose == MediaPurpose.ProfileAvatar &&
            m.OwnerKind == MediaOwnerKind.TenantUser && m.OwnerTenantId == tenant);
        // No release/status exclusion and no byte materialization.
        try
        {
            if (await inventory.Where(m => m.OwnerUserId == owner.UserId).LongCountAsync(cancellationToken)
                    >= AvatarMediaLimits.MaxStoredPerUser ||
                await inventory.LongCountAsync(cancellationToken) >= AvatarMediaLimits.MaxStoredPerTenant)
                throw new AvatarStorageCapacityException();
        }
        catch (Exception exception) when (IsSerializationConflict(exception))
        {
            throw new AvatarStorageContentionException();
        }
    }

    public async Task StoreAsync(Media media, MediaOwnerScope owner, CancellationToken cancellationToken)
    {
        RequireOwner(owner);
        ValidatePrepared(media, owner);
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Avatar store requires an independent clean persistence boundary.");

        // Do not retry an uncertain commit; a durable-but-unbound record still
        // consumes capacity. Known serialization/deadlock conflicts fail closed.
        var commitAttempted = false;
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                if (commitAttempted)
                    throw new InvalidOperationException("Avatar persistence commit outcome is uncertain.");
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                await CheckCapacityAsync(owner, cancellationToken);
                RequireOwner(owner);
                db.Media.Add(media);
                await db.SaveChangesAsync(cancellationToken);
                RequireOwner(owner);
                commitAttempted = true;
                await tx.CommitAsync(cancellationToken);
            });
        }
        catch (Exception exception) when (IsSerializationConflict(exception))
        {
            throw new AvatarStorageContentionException();
        }
        finally
        {
            // Do not leave a failed graph (or successful large payload) tracked
            // in a longer-lived scoped context. Never clear unrelated entries.
            foreach (var binary in media.Binaries.ToArray())
                db.Entry(binary).State = EntityState.Detached;
            db.Entry(media).State = EntityState.Detached;
        }
    }

    private static void ValidatePrepared(Media media, MediaOwnerScope owner)
    {
        if (media.Id == Guid.Empty || !media.IsOwnedBy(owner.UserId, owner.TenantId) ||
            media.Purpose != MediaPurpose.ProfileAvatar || media.MediaType != MediaType.Image ||
            media.ProcessingStatus != MediaProcessingStatus.Ready || media.AvatarReleasedAtUtc is not null ||
            media.Binaries.Count != 3 || media.Binaries.Select(b => b.VariantType).Distinct().Count() != 3 ||
            media.Binaries.Select(b => b.Id).Distinct().Count() != 3)
            throw new InvalidOperationException("Invalid prepared avatar metadata.");

        foreach (var binary in media.Binaries)
        {
            var limit = binary.VariantType switch
            {
                MediaVariantType.Original => AvatarMediaLimits.MaxInputBytes,
                MediaVariantType.Optimized => AvatarMediaLimits.MaxOptimizedBytes,
                MediaVariantType.Thumbnail => AvatarMediaLimits.MaxThumbnailBytes,
                _ => 0
            };
            if (binary.Id == Guid.Empty || binary.MediaId != media.Id ||
                binary.Data is not { Length: > 0 } || binary.Data.LongLength > limit ||
                binary.FileSize != binary.Data.LongLength ||
                (binary.VariantType == MediaVariantType.Original && binary.FileSize != media.FileSize))
                throw new InvalidOperationException("Invalid prepared avatar variants.");
        }
    }

    private static bool IsSerializationConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is SqlException { Number: 1205 or 3960 } ||
                current is PostgresException { SqlState: "40001" or "40P01" })
                return true;
        return false;
    }
}
