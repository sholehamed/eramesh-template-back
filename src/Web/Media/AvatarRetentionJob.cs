using Hangfire;

namespace Server.Media;

/// <summary>Opt-in recurring job using the existing installation's Hangfire storage.</summary>
public sealed class AvatarRetentionJob(AvatarRetentionCheckpoint checkpoint,
    AvatarRetentionCleanup cleanup, IConfiguration configuration, ILogger<AvatarRetentionJob> logger)
{
    public const string EnabledKey = "FileStorage:AvatarRetention:Enabled";
    public const string RecurringId = "eramesh-avatar-retention-v1";
    public const string Schedule = "*/15 * * * *";

    // No retry storm: the next recurring invocation resumes the last committed
    // checkpoint. A lost commit response is safe whether the cursor advanced or not.
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken ct)
    {
        // Also gate execution, not just registration: old/queued jobs after
        // disabling the flag must not touch the checkpoint or delete media.
        if (!configuration.GetValue<bool>(EnabledKey)) return;
        var result = await checkpoint.RunAsync(
            (cursor, token) => cleanup.RunCycleSliceAsync(100, 10, cursor, token), ct);
        logger.LogInformation(
            "Avatar retention slice: scanned {Scanned}, deleted {Deleted}, referenced {Referenced}, no longer eligible {Skipped}, cycle complete {Complete}.",
            result.Scanned, result.Deleted, result.Referenced, result.NoLongerEligible, result.Next is null);
    }

    public static void RegisterIfEnabled(IServiceProvider services, IConfiguration configuration)
    {
        // Missing/false does not write Hangfire state at startup. Previously
        // registered triggers become no-ops when all workers use the false flag.
        if (!configuration.GetValue<bool>(EnabledKey)) return;
        services.GetRequiredService<IRecurringJobManager>().AddOrUpdate<AvatarRetentionJob>(
            RecurringId, job => job.RunAsync(CancellationToken.None), Schedule,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
