using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Provider-specific migration ledger evidence for the normalized Permission.Code constraint.</summary>
internal static class PermissionUniquenessMigration
{
    internal static string For(IdentityDbContext db) =>
        db.Database.ProviderName switch
        {
            "Microsoft.EntityFrameworkCore.SqlServer" => "20261024200000_permissioncodeuniqueness",
            "Npgsql.EntityFrameworkCore.PostgreSQL" => "20261226212506_IdentityAuditLedgers",
            _ => throw new NotSupportedException("Unsupported Identity migration provider.")
        };
}
