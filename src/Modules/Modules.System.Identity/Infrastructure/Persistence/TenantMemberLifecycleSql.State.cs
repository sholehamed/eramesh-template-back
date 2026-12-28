using System.Data;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Classify inactive members using only trusted tenant-local lifecycle evidence.</summary>
internal static partial class TenantMemberLifecycleSql
{
    internal const string Pending = "pending_activation";
    internal const string PreviouslyActivated = "inactive_previously_activated";
    internal const string Unknown = "inactive_unknown";

    internal static async Task<IReadOnlyDictionary<Guid, string>> ReadInactiveStatesAsync(
        IdentityDbContext db, Guid tenantId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || ids.Count > 20 || ids.Any(id => id == Guid.Empty))
            throw new ArgumentException("Invalid bounded member lifecycle query.");
        var result = ids.Distinct().ToDictionary(id => id, _ => Unknown);
        if (ids.Count == 0 || !TenantSecuritySql.Supports(db)) return result;

        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await connection.OpenAsync(ct);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            // The only dynamic SQL fragment is a bounded list of generated parameter
            // names; all tenant/member IDs are typed parameters, never SQL text.
            var pg = db.Database.IsNpgsql();
            string Q(string name) => pg ? $"\"{name}\"" : $"[{name}]";
            var parameters = result.Keys.Select((id, i) => (id, name: $"@id{i}")).ToArray();
            var table = pg ? Q("TenantMemberLifecycleAuditEntries") : "[dbo].[TenantMemberLifecycleAuditEntries]";
            var action = Q("Action");
            var target = Q("TargetUserId");
            cmd.CommandText = $"""
                SELECT {target},
                    MAX(CASE WHEN {action} = 'create_inactive' THEN 1 ELSE 0 END),
                    MAX(CASE WHEN {action} IN ('invite_activated','temp_activated','suspended','reactivated') THEN 1 ELSE 0 END)
                FROM {table}
                WHERE {Q("TenantId")} = @tenant AND {target} IN ({string.Join(",", parameters.Select(x => x.name))})
                  AND {action} IN ('create_inactive','invite_activated','temp_activated','suspended','reactivated')
                GROUP BY {target}
                """;
            ProviderDbCommand.AddParameter(cmd, "@tenant", DbType.Guid, tenantId);
            foreach (var item in parameters)
                ProviderDbCommand.AddParameter(cmd, item.name, DbType.Guid, item.id);

            await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(cmd, ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                if (!result.ContainsKey(id)) throw new InvalidOperationException("Unexpected member evidence.");
                result[id] = reader.GetInt32(2) == 1 ? PreviouslyActivated :
                    reader.GetInt32(1) == 1 ? Pending : Unknown;
            }
            return result;
        }
        finally
        {
            if (opened) await connection.CloseAsync();
        }
    }

    internal static async Task<bool> IsPendingAsync(IdentityDbContext db, Guid tenantId, Guid memberId, CancellationToken ct)
    {
        if (memberId == Guid.Empty) return false;
        var states = await ReadInactiveStatesAsync(db, tenantId, [memberId], ct);
        return states[memberId] == Pending;
    }
}
