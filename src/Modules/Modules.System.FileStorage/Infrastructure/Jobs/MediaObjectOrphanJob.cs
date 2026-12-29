using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;

namespace Modules.System.FileStorage.Infrastructure.Jobs;

/// <summary>Explicitly opt-in, installation-local terminal object maintenance.</summary>
public sealed class MediaObjectOrphanJob(IServiceScopeFactory scopeFactory,
    IConfiguration configuration, ILogger<MediaObjectOrphanJob> logger)
{
    public const string EnabledKey = "FileStorage:ObjectStorage:OrphanCleanup:Enabled";
    public const string RecurringId = "eramesh-object-orphan-v1";
    public const string Schedule = "*/15 * * * *";

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken ct)
    {
        // Old queued invocations also respect the flag. Resolve no object
        // client, DbContext or checkpoint when disabled.
        if (!configuration.GetValue<bool>(EnabledKey)) return;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var scope = scopeFactory.CreateScope();
            var sweep = scope.ServiceProvider.GetRequiredService<MediaObjectOrphanSweep>();
            var result = await sweep.RunAsync(ct: ct);
            logger.LogInformation(
                "Object orphan slice: scanned {Scanned}, quarantined {Quarantined}, absence confirmed {Absent}, ineligible {Ineligible}, cycle complete {Complete}.",
                result.Scanned, result.Quarantined, result.AbsenceConfirmed, result.Ineligible, result.CycleComplete);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex)
        {
            // Hangfire persists exceptions. Do not retain SDK messages, URLs,
            // object keys or inner exception payloads. A failed slice resumes
            // from its previous committed checkpoint on the next trigger.
            logger.LogWarning("Object orphan slice failed ({FailureType}).", ex.GetType().Name);
            throw new InvalidOperationException("Object orphan cleanup failed. Review worker and storage configuration.");
        }
    }

    public static void RegisterIfEnabled(IServiceProvider services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>(EnabledKey)) return;
        // Syntactic validation only; this does not contact the bucket or
        // establish DELETE authorization. Operational acceptance is separate.
        using var store = S3MediaObjectStore.FromConfiguration(configuration);
        services.GetRequiredService<IRecurringJobManager>().AddOrUpdate<MediaObjectOrphanJob>(
            RecurringId, job => job.RunAsync(CancellationToken.None), Schedule,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
