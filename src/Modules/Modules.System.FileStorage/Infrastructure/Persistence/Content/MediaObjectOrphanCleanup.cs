using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content;

// Explicit internal maintenance only. Never removes the independent journal.
// No source binary anywhere in the DB is the prerequisite, not merely a
// released avatar, missing identity reference or old pending reservation.
internal sealed class MediaObjectOrphanCleanup(AppDbContext db, S3MediaObjectStore store, TimeProvider? clock = null)
{
    internal static readonly TimeSpan MinimumQuarantine = TimeSpan.FromHours(24);
    internal const int MaximumBatchSize = 100;
    internal sealed record Cursor(DateTime CreatedAtUtc, Guid BinaryId);
    internal enum Outcome { Ineligible, Quarantined, AbsenceConfirmed }

    internal string Destination => CanonicalHash(store.DestinationFingerprint)
        ? store.DestinationFingerprint! : throw new InvalidOperationException("Object destination is not configured.");

    internal DateTime Now
    {
        get
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            return now.AddTicks(-(now.Ticks % 10));
        }
    }

    // Fixed cutoff + keyset allows a maintenance coordinator to advance over
    // retained tombstones and repeat full sweeps, including delayed writes.
    internal async Task<List<Cursor>> ListAfterAsync(DateTime cutoffUtc, int limit, Cursor? after = null,
        CancellationToken ct = default)
    {
        if (cutoffUtc.Kind != DateTimeKind.Utc || cutoffUtc > Now || cutoffUtc < DateTime.MinValue.Add(MinimumQuarantine))
            throw new ArgumentException("Invalid orphan sweep cutoff.");
        if (limit is < 1 or > MaximumBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var destination = Destination;
        var mature = cutoffUtc.Subtract(MinimumQuarantine);
        var query = db.Set<MediaObjectWriteIntent>().AsNoTracking().Where(j =>
            j.DestinationFingerprint == destination && j.CreatedAtUtc <= cutoffUtc &&
            (j.OrphanedAtUtc == null || j.OrphanedAtUtc <= mature) &&
            !db.MediaBinaries.Any(b => b.Id == j.Id));
        if (after is not null)
        {
            if (after.CreatedAtUtc.Kind != DateTimeKind.Utc || after.CreatedAtUtc > cutoffUtc || after.BinaryId == Guid.Empty)
                throw new ArgumentException("Invalid orphan sweep cursor.");
            query = query.Where(j => j.CreatedAtUtc > after.CreatedAtUtc ||
                (j.CreatedAtUtc == after.CreatedAtUtc && j.Id.CompareTo(after.BinaryId) > 0));
        }

        var rows = await query.OrderBy(j => j.CreatedAtUtc).ThenBy(j => j.Id).Take(limit)
            .Select(j => new Cursor(j.CreatedAtUtc, j.Id)).ToListAsync(ct);
        return rows.Select(row => row with { CreatedAtUtc = DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc) }).ToList();
    }

    internal async Task<Outcome> CleanupOneAsync(Guid binaryId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (binaryId == Guid.Empty)
            return Outcome.Ineligible;
        if (db.Database.CurrentTransaction is not null || global::System.Transactions.Transaction.Current is not null ||
            db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Orphan cleanup requires an independent clean context.");

        var destination = Destination;
        var rows = db.Set<MediaObjectWriteIntent>().AsNoTracking().Where(j =>
            j.Id == binaryId && j.DestinationFingerprint == destination &&
            !db.MediaBinaries.Any(b => b.Id == j.Id));
        var journal = await rows.SingleOrDefaultAsync(ct);
        if (journal is null)
            return Outcome.Ineligible;
        if (journal.DestinationFingerprint != destination)
            throw new InvalidOperationException("Orphan destination does not match.");
        var address = MediaObjectAddress.Create(new MediaOwnerScope(journal.OwnerUserId, journal.OwnerTenantId),
            journal.MediaId, journal.Id, journal.VariantType);
        if (!address.Matches(journal.StorageLocator) || journal.RowVersion is not { Length: 8 })
            throw new InvalidOperationException("Orphan identity is invalid.");

        var now = Now;
        if (journal.OrphanedAtUtc is null)
        {
            if (journal.CreatedAtUtc > now || (journal.VerifiedAtUtc is DateTime verified && verified > now))
                throw new InvalidOperationException("Orphan observation predates journal evidence.");

            // Atomic terminal marker; no DELETE on this first observation.
            // New reserve/verify/publish/read operations reject this marker.
            var changed = await rows.Where(j => j.OrphanedAtUtc == null && j.RowVersion == journal.RowVersion)
                .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.OrphanedAtUtc, (DateTime?)now), ct);
            return changed == 1 ? Outcome.Quarantined : Outcome.Ineligible;
        }
        if (journal.OrphanedAtUtc.Value > now.Subtract(MinimumQuarantine))
            return Outcome.Quarantined;

        // Recheck the same tombstone and absence of any source immediately
        // before remote I/O. Legitimate IDs are never recycled. A delayed PUT
        // started before quarantine can still arrive; always retain/revisit
        // the tombstone instead of treating deletion as a final state.
        if (!await rows.AnyAsync(j => j.RowVersion == journal.RowVersion &&
            j.OrphanedAtUtc == journal.OrphanedAtUtc, ct))
            return Outcome.Ineligible;
        await store.DeleteAndConfirmAbsentAsync(address, ct);
        if (!await rows.AnyAsync(j => j.RowVersion == journal.RowVersion &&
            j.OrphanedAtUtc == journal.OrphanedAtUtc, ct))
            return Outcome.Ineligible;
        return Outcome.AbsenceConfirmed;
    }

    private static bool CanonicalHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}
