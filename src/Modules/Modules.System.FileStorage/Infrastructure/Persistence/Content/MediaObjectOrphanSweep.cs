using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Hangfire.Storage;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content;

// Explicit, installation-local maintenance. Reuse the avatar retention
// Hangfire lock/hash protocol, with a separate destination-bound checkpoint.
// No recurring job/DI registration or implicit invocation in this increment.
internal sealed class MediaObjectOrphanSweep(JobStorage storage, MediaObjectOrphanCleanup cleanup)
{
    internal const string StateKey = "eramesh:object-orphan:v1";
    internal const string LockKey = StateKey + ":lock";
    private const string Field = "checkpoint";

    private sealed record Position(
        [property: JsonRequired] DateTime CutoffUtc,
        [property: JsonRequired] DateTime CreatedAtUtc,
        [property: JsonRequired] Guid BinaryId);

    private sealed record State(
        [property: JsonRequired] Guid Revision,
        [property: JsonRequired] string Destination,
        [property: JsonRequired] Position? Next);

    internal sealed record SliceResult(int Scanned, int Quarantined, int AbsenceConfirmed,
        int Ineligible, bool CycleComplete);

    // One bounded page per invocation; failure or cancellation leaves the
    // prior cursor untouched. Replaying a partly completed page is safe.
    internal async Task<SliceResult> RunAsync(int limit = MediaObjectOrphanCleanup.MaximumBatchSize,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > MediaObjectOrphanCleanup.MaximumBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        ct.ThrowIfCancellationRequested();
        var destination = cleanup.Destination;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        using var connection = storage.GetConnection();
        using var distributedLock = connection.AcquireDistributedLock(LockKey, TimeSpan.FromSeconds(5));
        budget.Token.ThrowIfCancellationRequested();

        var previousRaw = ReadRaw(connection);
        var previous = Decode(previousRaw, destination, cleanup.Now);
        var cutoff = previous?.CutoffUtc ?? cleanup.Now;
        var after = previous is null ? null :
            new MediaObjectOrphanCleanup.Cursor(previous.CreatedAtUtc, previous.BinaryId);
        var rows = await cleanup.ListAfterAsync(cutoff, limit, after, budget.Token);
        var quarantined = 0;
        var absent = 0;
        var ineligible = 0;
        foreach (var row in rows)
        {
            budget.Token.ThrowIfCancellationRequested();
            switch (await cleanup.CleanupOneAsync(row.BinaryId, budget.Token))
            {
                case MediaObjectOrphanCleanup.Outcome.Quarantined: quarantined++; break;
                case MediaObjectOrphanCleanup.Outcome.AbsenceConfirmed: absent++; break;
                case MediaObjectOrphanCleanup.Outcome.Ineligible: ineligible++; break;
                default: throw new InvalidOperationException("Unknown orphan cleanup outcome.");
            }
        }

        // Retained tombstones are revisited after completing each cycle.
        // No per-object permanent success claim, even after confirmed absence.
        var next = rows.Count == limit
            ? new Position(cutoff, rows[^1].CreatedAtUtc, rows[^1].BinaryId)
            : null;
        Validate(next, cleanup.Now);
        budget.Token.ThrowIfCancellationRequested();
        if (!string.Equals(previousRaw, ReadRaw(connection), StringComparison.Ordinal))
            throw new InvalidOperationException("Orphan sweep checkpoint changed during the slice.");
        var payload = JsonSerializer.Serialize(new State(Guid.NewGuid(), destination, next));
        budget.Token.ThrowIfCancellationRequested();
        using var transaction = connection.CreateWriteTransaction();
        transaction.SetRangeInHash(StateKey, new Dictionary<string, string> { [Field] = payload });
        transaction.Commit();
        return new SliceResult(rows.Count, quarantined, absent, ineligible, next is null);
    }

    private static string? ReadRaw(IStorageConnection connection)
    {
        var hash = connection.GetAllEntriesFromHash(StateKey);
        if (hash is null || hash.Count == 0) return null;
        if (!hash.TryGetValue(Field, out var raw) || string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Orphan sweep checkpoint is malformed.");
        return raw;
    }

    private static Position? Decode(string? raw, string destination, DateTime now)
    {
        if (raw is null) return null;
        State? state;
        try { state = JsonSerializer.Deserialize<State>(raw); }
        catch (JsonException)
        {
            throw new InvalidOperationException("Orphan sweep checkpoint is malformed.");
        }
        if (state is null || state.Revision == Guid.Empty ||
            !string.Equals(state.Destination, destination, StringComparison.Ordinal))
            throw new InvalidOperationException("Orphan sweep checkpoint is malformed or destination changed.");
        Validate(state.Next, now);
        return state.Next;
    }

    private static void Validate(Position? position, DateTime now)
    {
        if (position is not null &&
            (position.BinaryId == Guid.Empty || position.CutoffUtc.Kind != DateTimeKind.Utc ||
             position.CreatedAtUtc.Kind != DateTimeKind.Utc ||
             position.CreatedAtUtc > position.CutoffUtc || position.CutoffUtc > now ||
             position.CutoffUtc < DateTime.MinValue.Add(MediaObjectOrphanCleanup.MinimumQuarantine)))
            throw new InvalidOperationException("Orphan sweep checkpoint is malformed.");
    }
}
