using System.Data;
using Infrastructure.Shared.Observability;
using Modules.System.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// Tenant-local, bounded read model for the existing append-only SQL ledgers.
/// No secret hashes, invitation tokens, passwords, or caller-supplied TenantId.
/// The endpoint separately enforces live local Owner + MEMBERS.READ authority.
/// </summary>
public static class TenantMemberAuditReader
{
    public const int PageSize = 20;

    public sealed record Entry(
        Guid Id, string Category, string Action, DateTime OccurredAtUtc,
        Guid ActorUserId, string? ActorUserName,
        Guid TargetUserId, string? TargetUserName, string? RoleName);

    public sealed record Page(IReadOnlyList<Entry> Items, int PageNumber, bool HasNext);

    public static async Task<Page> ReadAsync(
        IdentityDbContext db, Guid tenantId, int page, Guid? memberId,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || page is < 1 or > 1000 ||
            memberId == Guid.Empty || !IdentityAuditSql.Supports(db))
            throw new ArgumentException("Invalid Tenant member audit query.");

        // Explicit TenantId on BOTH ledgers and BOTH user joins. These tables
        // intentionally have no EF query filter and retain records for deleted
        // users; never rely on a caller-controlled ID or the ambient filter.

        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);
        try
        {
            await using var command = IdentityAuditSql.ReadCommand(db, IdentityAuditSql.Query.MemberTimeline,
                tenantId, memberId, (page - 1) * PageSize, PageSize + 1);

            var rows = new List<Entry>(PageSize + 1);
            await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(command, ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new Entry(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
                    reader.GetGuid(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetGuid(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
            }
            return new Page(rows.Take(PageSize).ToArray(), page, rows.Count > PageSize);
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }
}
