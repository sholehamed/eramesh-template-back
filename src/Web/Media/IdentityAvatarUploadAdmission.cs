using System.Threading.RateLimiting;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.Identity.Application.Abstractions;

namespace Server.Media;

/// <summary>Process-wide resource protection; durable storage limits remain authoritative.</summary>
public sealed class AvatarUploadLimiter : IDisposable
{
    public const int MaxConcurrent = 2;
    public const int AttemptsPerUser = 4;
    public const int AttemptsPerTenant = 16;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly PartitionedRateLimiter<MediaOwnerScope> global =
        PartitionedRateLimiter.Create<MediaOwnerScope, int>(owner =>
            RateLimitPartition.GetConcurrencyLimiter(0, _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = MaxConcurrent, QueueLimit = 0
            }));
    private readonly PartitionedRateLimiter<MediaOwnerScope> users =
        PartitionedRateLimiter.Create<MediaOwnerScope, (Guid, Guid)>(owner =>
            RateLimitPartition.GetFixedWindowLimiter((owner.TenantId.GetValueOrDefault(), owner.UserId), _ => Options(AttemptsPerUser)));
    private readonly PartitionedRateLimiter<MediaOwnerScope> tenants =
        PartitionedRateLimiter.Create<MediaOwnerScope, Guid>(owner =>
            RateLimitPartition.GetFixedWindowLimiter(owner.TenantId.GetValueOrDefault(), _ => Options(AttemptsPerTenant)));

    private static FixedWindowRateLimiterOptions Options(int limit) => new()
    {
        PermitLimit = limit, Window = Window, AutoReplenishment = true, QueueLimit = 0
    };

    // Concurrency first: busy requests do not consume per-user attempts.
    // Once a frequency permit is consumed it is not refunded on body/validation
    // failure. No waiting queue and no untrusted IP/tenant header partitions.
    public AvatarUploadAdmission TryAcquire(MediaOwnerScope owner)
    {
        if (owner.UserId == Guid.Empty || owner.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return new(AvatarUploadAdmissionStatus.Denied);
        RateLimitLease? running = global.AttemptAcquire(owner);
        if (!running.IsAcquired)
        {
            running.Dispose();
            return new(AvatarUploadAdmissionStatus.Limited);
        }

        try
        {
            using var user = users.AttemptAcquire(owner);
            if (!user.IsAcquired) return new(AvatarUploadAdmissionStatus.Limited);
            using var tenant = tenants.AttemptAcquire(owner);
            if (!tenant.IsAcquired) return new(AvatarUploadAdmissionStatus.Limited);
            var result = new AvatarUploadAdmission(AvatarUploadAdmissionStatus.Granted, running);
            running = null;
            return result;
        }
        finally { running?.Dispose(); }
    }

    public void Dispose()
    {
        global.Dispose();
        users.Dispose();
        tenants.Dispose();
    }
}

public sealed class IdentityAvatarUploadAdmission(IMediaOwnerContext owners, AvatarUploadLimiter limiter)
    : IUserAvatarUploadAdmission
{
    public int MaxInputBytes => AvatarMediaLimits.MaxInputBytes;

    public AvatarUploadAdmission TryAcquire()
    {
        var owner = owners.GetWriteOwner();
        if (owner is null || owner.UserId == Guid.Empty || owner.TenantId is not Guid tenant || tenant == Guid.Empty)
            return new(AvatarUploadAdmissionStatus.Denied);
        return limiter.TryAcquire(owner);
    }
}
