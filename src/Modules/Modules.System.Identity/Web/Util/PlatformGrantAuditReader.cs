using System.Data;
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

    public static async Task<PagedList<Entry>> ReadAsync(IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal,
        int pageNumber, int pageSize, string? search, CancellationToken ct = default)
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
            await using var countCmd = IdentityAuditSql.PlatformGrantReadCommand(db, master, term, subject,
                countOnly: true, skip: 0, take: 0);
            var count = Convert.ToInt32(await SourceOwnedSqlTrace.ExecuteScalarAsync(countCmd, ct));
            var rows = new List<Entry>(pageSize);
            await using (var command = IdentityAuditSql.PlatformGrantReadCommand(db, master, term, subject,
                countOnly: false, skip: (pageNumber - 1) * pageSize, take: pageSize))
            await using (var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(command, ct))
            {
                while (await reader.ReadAsync(ct))
                    rows.Add(new Entry(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                        reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetBoolean(6),
                        reader.IsDBNull(7) ? null : reader.GetBoolean(7),
                        DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)));
            }
            await tx.CommitAsync(ct);
            return new PagedList<Entry>(rows, count, pageNumber, pageSize);
        });
    }
}
