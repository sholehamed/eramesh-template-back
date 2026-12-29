using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Shared.Persistence;

/// <summary>Read-only checks shared by the explicit deployment job and the serving host.</summary>
public static class MigrationLedger
{
    public static async Task VerifyKnownAsync(DbContext db, CancellationToken ct = default)
    {
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (known.Length == 0 ||
            !known.Take(applied.Length).SequenceEqual(applied, StringComparer.Ordinal))
            throw new InvalidOperationException("The database migration ledger does not match the deployed assembly.");
    }

    public static async Task VerifyCurrentAsync(DbContext db, CancellationToken ct = default)
    {
        await VerifyKnownAsync(db, ct);
        if ((await db.Database.GetPendingMigrationsAsync(ct)).Any())
            throw new InvalidOperationException("Database migration ledger has pending migrations. Run the approved deployment Migrator first.");
    }
}
