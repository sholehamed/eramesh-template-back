using System.Data;
using Infrastructure.Shared.Observability;
using Modules.System.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// Owner-only endpoint consumer; SQL itself always binds BOTH TenantId and GroupId.
/// Unattributed links are informational: old valid grants predate the ledgers.
/// No mutation, repair, bulk read or secret fields are exposed.
/// </summary>
public static class TenantGroupSecurityAuditReader
{
    public const int PageSize = 20;
    public sealed record Entry(
        Guid Id, string Category, string Action, DateTime OccurredAtUtc,
        Guid ActorUserId, string? ActorUserName,
        Guid? TargetUserId, string? TargetUserName,
        Guid? RoleId, string? RoleName,
        string? PreviousName, string? CurrentName,
        bool? PreviousActive, bool? CurrentActive);

    public sealed record Integrity(
        int MemberLinks, int RoleLinks, int OwnerMemberLinks,
        int InvalidMemberLinks, int InvalidRoleLinks,
        int UnattributedMemberLinks, int UnattributedRoleLinks);

    public sealed record Page(
        Guid GroupId, string GroupName, IReadOnlyList<Entry> Items,
        int PageNumber, bool HasNext, Integrity Integrity);

    public static async Task<Page> ReadAsync(
        IdentityDbContext db, Guid tenantId, Guid groupId, string groupName,
        int page, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || groupId == Guid.Empty ||
            page is < 1 or > 1000 || !IdentityAuditSql.Supports(db))
            throw new ArgumentException("Invalid Tenant group audit query.");

        // All three append-only ledgers explicitly filter by both identifiers.
        // Joins to mutable user names additionally restrict TenantId. A deleted
        // actor/target keeps their stable GUID without leaking foreign user data.

        // Read-only assessment of retained (including historical) links. An
        // absent audit "grant" can mean legitimate pre-ledger state: call it
        // "unattributed", NEVER a proven unauthorized privilege.
        // Link foreign keys may be globally valid while TenantIds disagree.

        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);
        try
        {
            await using var timeline = IdentityAuditSql.ReadCommand(db, IdentityAuditSql.Query.GroupTimeline,
                tenantId, groupId, (page - 1) * PageSize, PageSize + 1);

            var rows = new List<Entry>(PageSize + 1);
            await using (var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(timeline, ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new Entry(
                        reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                        DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
                        reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetGuid(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7),
                        reader.IsDBNull(8) ? null : reader.GetGuid(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.IsDBNull(11) ? null : reader.GetString(11),
                        reader.IsDBNull(12) ? null : reader.GetBoolean(12),
                        reader.IsDBNull(13) ? null : reader.GetBoolean(13)));
                }
            }

            await using var diagnostics = IdentityAuditSql.ReadCommand(db, IdentityAuditSql.Query.GroupIntegrity,
                tenantId, groupId);
            await using var stats = await SourceOwnedSqlTrace.ExecuteReaderAsync(diagnostics, ct);
            if (!await stats.ReadAsync(ct))
                throw new InvalidOperationException("Group integrity query returned no result.");
            var snapshot = new Integrity(
                stats.GetInt32(0), stats.GetInt32(1), stats.GetInt32(2),
                stats.GetInt32(3), stats.GetInt32(4), stats.GetInt32(5),
                stats.GetInt32(6));
            return new Page(groupId, groupName, rows.Take(PageSize).ToArray(),
                page, rows.Count > PageSize, snapshot);
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }
}
