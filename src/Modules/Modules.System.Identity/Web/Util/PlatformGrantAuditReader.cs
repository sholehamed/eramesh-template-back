using System.Data;
using System.Data.Common;
using System.Security.Claims;
using Application.Shared.Models;
using Infrastructure.Shared.Observability;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;

namespace Modules.System.Identity.Web.Util;

/// <summary>Bounded, read-only view over the Master append-only grant ledger.
/// IDs are historical references; no credential fields or live entity snapshots.</summary>
public static class PlatformGrantAuditReader
{
    public sealed record Entry(Guid Id, Guid ActorUserId, string Kind, Guid TargetId,
        Guid RelatedId, string Action, bool? PreviousGrant, bool? CurrentGrant, DateTime OccurredAtUtc);

    public sealed record LifecycleEntry(Guid Id, Guid ActorUserId, Guid TargetUserId, string Action,
        DateTime OccurredAtUtc, bool? PreviousIsActive, bool? CurrentIsActive,
        bool? PreviousIsLockedOut, bool? CurrentIsLockedOut);
    public sealed record DenialEntry(Guid Id, Guid? ActorUserId, string HttpMethod, string RouteTemplate,
        string Outcome, DateTime OccurredAtUtc);

    public static Task<PagedList<Entry>> ReadAsync(IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal,
        int pageNumber, int pageSize, string? search, CancellationToken ct = default) =>
        ReadPageAsync(db, gateway, principal, IdentityAuditSql.PlatformLedger.Grant, pageNumber, pageSize, search,
            reader => new Entry(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5),
                NullableBool(reader, 6), NullableBool(reader, 7), Utc(reader, 8)), ct);

    public static Task<PagedList<LifecycleEntry>> ReadLifecycleAsync(IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal,
        int pageNumber, int pageSize, string? search, CancellationToken ct = default) =>
        ReadPageAsync(db, gateway, principal, IdentityAuditSql.PlatformLedger.Lifecycle, pageNumber, pageSize, search,
            reader => new LifecycleEntry(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
                Utc(reader, 4), NullableBool(reader, 5), NullableBool(reader, 6), NullableBool(reader, 7), NullableBool(reader, 8)), ct);

    public static Task<PagedList<DenialEntry>> ReadDenialsAsync(IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal,
        int pageNumber, int pageSize, string? search, CancellationToken ct = default) =>
        ReadPageAsync(db, gateway, principal, IdentityAuditSql.PlatformLedger.Denial, pageNumber, pageSize, search,
            reader => new DenialEntry(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), Utc(reader, 5)), ct);

    private static bool? NullableBool(DbDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetBoolean(index);
    private static DateTime Utc(DbDataReader reader, int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);

    private static async Task<PagedList<T>> ReadPageAsync<T>(IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal, IdentityAuditSql.PlatformLedger ledger,
        int pageNumber, int pageSize, string? search, Func<DbDataReader, T> map, CancellationToken ct)
    {
        if (pageNumber is < 1 or > 10000 || pageSize is < 1 or > 100 || search?.Length > 100)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));

        var term = (search ?? "").Trim().ToLowerInvariant();
        Guid? subject = Guid.TryParse(term, out var parsed) ? parsed : null;
        var master = DefaultSeedData.MasterTenant.Id;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            using var scope = await gateway.BeginAsync(principal, cancellationToken: ct);
            await using var countCmd = IdentityAuditSql.PlatformHistoryReadCommand(db, ledger, master, term, subject,
                countOnly: true, skip: 0, take: 0);
            var count = Convert.ToInt32(await SourceOwnedSqlTrace.ExecuteScalarAsync(countCmd, ct));
            var rows = new List<T>(pageSize);
            await using (var command = IdentityAuditSql.PlatformHistoryReadCommand(db, ledger, master, term, subject,
                countOnly: false, skip: (pageNumber - 1) * pageSize, take: pageSize))
            await using (var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(command, ct))
            {
                while (await reader.ReadAsync(ct))
                    rows.Add(map(reader));
            }
            await tx.CommitAsync(ct);
            return new PagedList<T>(rows, count, pageNumber, pageSize);
        });
    }
}
