using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Hangfire.Storage;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

namespace Server.Media;

/// <summary>
/// Durable, installation-local continuation in the existing Hangfire store.
/// The lock serializes healthy workers; terminal conditional deletes remain
/// idempotent if an interrupted worker ever overlaps a replacement.
/// </summary>
public sealed class AvatarRetentionCheckpoint(JobStorage storage)
{
    public const string StateKey = "eramesh:avatar-retention:v1";
    public const string LockKey = StateKey + ":lock";
    private const string Field = "checkpoint";

    // Persist only the keyset, not tenant/user ownership or media contents.
    private sealed record Position(
        [property: JsonRequired] DateTime CutoffUtc,
        [property: JsonRequired] DateTime ReleasedAtUtc,
        [property: JsonRequired] Guid MediaId);
    private sealed record State(
        [property: JsonRequired] Guid Revision,
        [property: JsonRequired] Position? Next);

    public async Task<AvatarRetentionCleanup.CycleSliceResult> RunAsync(
        Func<AvatarRetentionCleanup.CycleCursor?, CancellationToken,
            Task<AvatarRetentionCleanup.CycleSliceResult>> runSlice,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Keep the work window well below the configured provider lease
        // defaults. A timeout publishes no new cursor.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        using var connection = storage.GetConnection();
        using var distributedLock = connection.AcquireDistributedLock(LockKey, TimeSpan.FromSeconds(5));
        budget.Token.ThrowIfCancellationRequested();

        var previousRaw = ReadRaw(connection);
        var previous = Decode(previousRaw);
        var result = await runSlice(previous, budget.Token);
        budget.Token.ThrowIfCancellationRequested();

        // If a provider lost its lock/session and another worker advanced,
        // refuse to overwrite the different revision. Never log the payload.
        if (!string.Equals(previousRaw, ReadRaw(connection), StringComparison.Ordinal))
            throw new InvalidOperationException("Avatar retention checkpoint changed during the slice.");

        var next = result.Next is null ? null : new Position(result.Next.CutoffUtc,
            result.Next.After.ReleasedAtUtc, result.Next.After.MediaId);
        Validate(next);
        var payload = JsonSerializer.Serialize(new State(Guid.NewGuid(), next));
        budget.Token.ThrowIfCancellationRequested();
        using var transaction = connection.CreateWriteTransaction();
        transaction.SetRangeInHash(StateKey, new Dictionary<string, string> { [Field] = payload });
        transaction.Commit();
        return result;
    }

    private static string? ReadRaw(IStorageConnection connection)
    {
        var hash = connection.GetAllEntriesFromHash(StateKey);
        if (hash is null || hash.Count == 0) return null;
        if (!hash.TryGetValue(Field, out var raw) || string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Avatar retention checkpoint is malformed.");
        return raw;
    }

    private static AvatarRetentionCleanup.CycleCursor? Decode(string? raw)
    {
        if (raw is null) return null;
        State? state;
        try { state = JsonSerializer.Deserialize<State>(raw); }
        catch (JsonException)
        {
            throw new InvalidOperationException("Avatar retention checkpoint is malformed.");
        }
        if (state is null || state.Revision == Guid.Empty)
            throw new InvalidOperationException("Avatar retention checkpoint is malformed.");
        Validate(state.Next);
        return state.Next is null ? null : new AvatarRetentionCleanup.CycleCursor(state.Next.CutoffUtc,
            new AvatarRetentionCandidateReader.Candidate(state.Next.MediaId, Guid.Empty, Guid.Empty,
                state.Next.ReleasedAtUtc));
    }

    private static void Validate(Position? position)
    {
        if (position is not null &&
            (position.MediaId == Guid.Empty || position.CutoffUtc.Kind != DateTimeKind.Utc ||
             position.ReleasedAtUtc.Kind != DateTimeKind.Utc ||
             position.ReleasedAtUtc > position.CutoffUtc ||
             position.CutoffUtc > DateTime.UtcNow.Subtract(AvatarRetentionDeleteWriter.MinimumAge)))
            throw new InvalidOperationException("Avatar retention checkpoint is malformed or not yet eligible.");
    }
}
