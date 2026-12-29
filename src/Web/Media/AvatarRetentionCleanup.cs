using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Server.Media;

/// <summary>
/// Explicit bounded maintenance operation; no HTTP endpoint, recurring job,
/// automatic activation or production configuration change. Terminal dedicated
/// avatar IDs cannot be rebound and are not assignable to product entities.
/// </summary>
public sealed class AvatarRetentionCleanup(AvatarRetentionCandidateReader candidates,
    AvatarRetentionDeleteWriter deletes, IdentityDbContext identity)
{
    public sealed record BatchResult(int Scanned, int Deleted, int Referenced, int NoLongerEligible,
        AvatarRetentionCandidateReader.Candidate? NextAfter);

    public async Task<BatchResult> RunBatchAsync(int limit, AvatarRetentionCandidateReader.Candidate? after = null,
        CancellationToken ct = default)
    {
        // This is a separate maintenance scope, never a request transaction.
        if (identity.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Avatar cleanup requires independent Identity reads.");

        var cutoff = DateTime.UtcNow.Subtract(AvatarRetentionDeleteWriter.MinimumAge);
        var rows = await candidates.ListAfterAsync(cutoff, limit, after, ct);
        var deleted = 0;
        var referenced = 0;
        var skipped = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            // The User table is unfiltered: include all persisted references
            // (disabled/foreign/legacy included). Failure propagates and stops
            // this pass; absence of a readable DB is not proof of no reference.
            if (await identity.Users.AsNoTracking().AnyAsync(u => u.ImageId == row.MediaId, ct))
            {
                referenced++;
                continue;
            }

            // A terminal ID has no future binding path. This final exact
            // FileStorage predicate prevents stale scans deleting other rows.
            if (await deletes.DeleteAsync(row, cutoff, ct)) deleted++;
            else skipped++;
        }

        // Cursor is a metadata-only continuation, not deletion authorization.
        // Advancing even when a row is referenced avoids a permanently blocked
        // leading page; each complete maintenance cycle starts again at null.
        return new BatchResult(rows.Count, deleted, referenced, skipped,
            rows.Count == limit ? rows[^1] : null);
    }
}
