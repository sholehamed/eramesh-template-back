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

    // A scheduler must durably carry the continuation between invocations.
    // The cutoff remains fixed for the entire sweep, so new releases do not
    // continually extend it. Each invocation has a finite work budget.
    public const int MaxBatchesPerSlice = 10;
    public sealed record CycleCursor(DateTime CutoffUtc, AvatarRetentionCandidateReader.Candidate After);
    public sealed record CycleSliceResult(int Batches, int Scanned, int Deleted, int Referenced,
        int NoLongerEligible, CycleCursor? Next);

    public async Task<CycleSliceResult> RunCycleSliceAsync(int batchSize, int maxBatches,
        CycleCursor? continuation = null, CancellationToken ct = default)
    {
        if (batchSize is < 1 or > AvatarRetentionCandidateReader.MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        if (maxBatches is < 1 or > MaxBatchesPerSlice)
            throw new ArgumentOutOfRangeException(nameof(maxBatches));

        var latestCutoff = DateTime.UtcNow.Subtract(AvatarRetentionDeleteWriter.MinimumAge);
        var cutoff = continuation?.CutoffUtc ?? latestCutoff;
        if (cutoff.Kind != DateTimeKind.Utc || cutoff > latestCutoff ||
            (continuation is not null && (continuation.After is null ||
                continuation.After.ReleasedAtUtc > cutoff)))
            throw new ArgumentException("Invalid retention cycle continuation.", nameof(continuation));

        var after = continuation?.After;
        var scanned = 0;
        var deleted = 0;
        var referenced = 0;
        var skipped = 0;
        for (var batch = 1; batch <= maxBatches; batch++)
        {
            ct.ThrowIfCancellationRequested();
            var result = await RunBatchAtAsync(cutoff, batchSize, after, ct);
            scanned += result.Scanned;
            deleted += result.Deleted;
            referenced += result.Referenced;
            skipped += result.NoLongerEligible;
            after = result.NextAfter;
            if (after is null)
                return new CycleSliceResult(batch, scanned, deleted, referenced, skipped, null);
        }
        // A failed slice publishes no cursor; retrying the previous input is
        // safe because each successful DELETE is independently committed.
        return new CycleSliceResult(maxBatches, scanned, deleted, referenced, skipped,
            new CycleCursor(cutoff, after!));
    }

    public Task<BatchResult> RunBatchAsync(int limit, AvatarRetentionCandidateReader.Candidate? after = null,
        CancellationToken ct = default)
        => RunBatchAtAsync(DateTime.UtcNow.Subtract(AvatarRetentionDeleteWriter.MinimumAge), limit, after, ct);

    private async Task<BatchResult> RunBatchAtAsync(DateTime cutoff, int limit,
        AvatarRetentionCandidateReader.Candidate? after, CancellationToken ct)
    {
        // This is a separate maintenance scope, never a request transaction.
        if (identity.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Avatar cleanup requires independent Identity reads.");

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
