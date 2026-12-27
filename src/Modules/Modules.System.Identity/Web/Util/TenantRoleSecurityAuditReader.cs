using System.Data;
using Infrastructure.Shared.Observability;
using Modules.System.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Web.Util;

/// <summary>Read-only role timeline over four existing tenant/role-bound ledgers.
/// The endpoint enforces all relevant live PAGEs and local Owner. Current name
/// is context only; historical names and permission codes come from the ledgers.</summary>
public static class TenantRoleSecurityAuditReader
{
    public const int PageSize = 20;
    public sealed record Entry(
        Guid Id, string Category, string Action, DateTime OccurredAtUtc,
        Guid ActorUserId, string? ActorUserName, Guid? TargetUserId, string? TargetUserName,
        Guid? GroupId, string? GroupName, Guid? PermissionId, string? PermissionCode,
        string? RoleName, string? PreviousName, string? CurrentName,
        bool? PreviousActive, bool? CurrentActive);

    public sealed record Page(Guid RoleId, string RoleName, IReadOnlyList<Entry> Items,
        int PageNumber, bool HasNext);

    public static async Task<Page> ReadAsync(IdentityDbContext db, Guid tenantId, Guid roleId,
        string roleName, int page, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || roleId == Guid.Empty || page is < 1 or > 1000 ||
            !IdentityAuditSql.Supports(db))
            throw new ArgumentException("Invalid Tenant role audit query.");

        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);
        try
        {
            await using var command = IdentityAuditSql.ReadCommand(db, IdentityAuditSql.Query.RoleTimeline,
                tenantId, roleId, (page - 1) * PageSize, PageSize + 1);
            var rows = new List<Entry>(PageSize + 1);
            await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(command, ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new Entry(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                    DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
                    reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetGuid(10), reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetString(13),
                    reader.IsDBNull(14) ? null : reader.GetString(14),
                    reader.IsDBNull(15) ? null : reader.GetBoolean(15), reader.IsDBNull(16) ? null : reader.GetBoolean(16)));
            }
            return new Page(roleId, roleName, rows.Take(PageSize).ToArray(), page, rows.Count > PageSize);
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }
}
