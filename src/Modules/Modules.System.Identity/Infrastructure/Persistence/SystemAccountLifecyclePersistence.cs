using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>
/// Explicit System-only CAS. EF translates the same bounded mutation to both
/// engines; no generic mapping or tracked update may overwrite security fields.
/// Like the previous SQL CAS these calls intentionally bypass SaveChanges
/// interceptors, require the caller's authorized serializable transaction,
/// and append the dedicated lifecycle audit in that same transaction.
/// </summary>
internal static class SystemAccountLifecyclePersistence
{
    private static IQueryable<User> Versioned(IdentityDbContext db, Guid target, string expectedVersion)
    {
        if (!SystemAccountFirstLoginSql.Supports(db) ||
            db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("System lifecycle requires a supported serializable transaction.");
        return db.Users.Where(x => x.Id == target && x.TenantId == null &&
            x.UserType == UserType.System && x.ConcurrencyStamp == expectedVersion);
    }

    internal static Task<int> SelfNameAsync(IdentityDbContext db, Guid id, string expected,
        string first, string last, string version, DateTime now, CancellationToken ct) =>
        Versioned(db, id, expected).Where(x => x.IsActive).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.FirstName, first)
            .SetProperty(x => x.LastName, last)
            .SetProperty(x => x.ConcurrencyStamp, version)
            .SetProperty(x => x.LastModifiedAt, now), ct);

    internal static Task<int> ProfileAsync(IdentityDbContext db, User previous, string expectedVersion,
        string first, string last, string email, string normalizedEmail, string stamp, string version,
        DateTime now, CancellationToken ct)
    {
        var confirmed = previous.Email == email && previous.EmailConfirmed;
        return Versioned(db, previous.Id, expectedVersion).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.FirstName, first)
            .SetProperty(x => x.LastName, last)
            .SetProperty(x => x.Email, email)
            .SetProperty(x => x.NormalizedEmail, normalizedEmail)
            .SetProperty(x => x.EmailConfirmed, confirmed)
            .SetProperty(x => x.SecurityStamp, stamp)
            .SetProperty(x => x.ConcurrencyStamp, version)
            .SetProperty(x => x.LastModifiedAt, now), ct);
    }

    internal static Task<int> StateAsync(IdentityDbContext db, Guid target, string expectedVersion,
        bool active, string stamp, string version, DateTime now, CancellationToken ct) =>
        Versioned(db, target, expectedVersion).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.IsActive, active)
            .SetProperty(x => x.SecurityStamp, stamp)
            .SetProperty(x => x.ConcurrencyStamp, version)
            .SetProperty(x => x.LastModifiedAt, now), ct);

    internal static Task<int> LockAsync(IdentityDbContext db, Guid target, string expectedVersion,
        bool locked, DateTime? lockEnd, int failures, string stamp, string version, DateTime now, CancellationToken ct) =>
        Versioned(db, target, expectedVersion).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.IsLockedOut, locked)
            .SetProperty(x => x.LockoutEndUtc, lockEnd)
            .SetProperty(x => x.AccessFailedCount, failures)
            .SetProperty(x => x.SecurityStamp, stamp)
            .SetProperty(x => x.ConcurrencyStamp, version)
            .SetProperty(x => x.LastModifiedAt, now), ct);

    private static void Param(DbCommand cmd, string key, DbType type, object value, int? size = null) =>
        ProviderDbCommand.AddParameter(cmd, key, type, value, size);

    internal static async Task AuditAsync(IdentityDbContext db, Guid actor, User previous,
        string action, string fields, string version, bool active, bool locked, CancellationToken ct)
    {
        await using var cmd = SystemAccountFirstLoginSql.Command(db,
            """
            INSERT INTO [dbo].[SystemAccountLifecycleAuditEntries]
                ([Id],[ActorUserId],[TargetUserId],[Action],[OccurredAtUtc],
                 [ChangedFields],[PreviousIsActive],[CurrentIsActive],
                 [PreviousIsLockedOut],[CurrentIsLockedOut],[PreviousVersion],[CurrentVersion])
            VALUES (@id,@actor,@target,@action,SYSUTCDATETIME(),
                @fields,@wasActive,@active,@wasLocked,@locked,@oldVersion,@version)
            """,
            """
            INSERT INTO "SystemAccountLifecycleAuditEntries"
                ("Id","ActorUserId","TargetUserId","Action","OccurredAtUtc",
                 "ChangedFields","PreviousIsActive","CurrentIsActive",
                 "PreviousIsLockedOut","CurrentIsLockedOut","PreviousVersion","CurrentVersion")
            VALUES (@id,@actor,@target,@action,clock_timestamp(),
                @fields,@wasActive,@active,@wasLocked,@locked,@oldVersion,@version)
            """);
        Param(cmd, "@id", DbType.Guid, Guid.NewGuid());
        Param(cmd, "@actor", DbType.Guid, actor);
        Param(cmd, "@target", DbType.Guid, previous.Id);
        Param(cmd, "@action", DbType.String, action, 32);
        Param(cmd, "@fields", DbType.String, fields, 128);
        Param(cmd, "@wasActive", DbType.Boolean, previous.IsActive);
        Param(cmd, "@active", DbType.Boolean, active);
        Param(cmd, "@wasLocked", DbType.Boolean, previous.IsLockedOut);
        Param(cmd, "@locked", DbType.Boolean, locked);
        Param(cmd, "@oldVersion", DbType.String, previous.ConcurrencyStamp!, 128);
        Param(cmd, "@version", DbType.String, version, 128);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("System lifecycle audit insert failed.");
    }
}
