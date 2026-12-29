using Amazon.Runtime;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Modules.System.FileStorage.Infrastructure.Jobs;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Infrastructure.Shared.Persistence;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using System.Net;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Orphan_cleanup_quarantines_missing_source_and_revisits_late_writes_without_losing_journal()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            await db.Database.MigrateAsync();
            var owner = new MediaOwnerScope(Guid.NewGuid(), Guid.NewGuid());
            byte[] data = [1, 2, 3, 255];
            var mediaId = Guid.NewGuid();
            var binaryId = Guid.NewGuid();
            Media Source()
            {
                var media = Media.CreateOwned(mediaId, "fixture.bin", "application/octet-stream", data.LongLength,
                    MediaType.File, owner.UserId, owner.TenantId);
                media.AddBinary(MediaBinary.Create(binaryId, mediaId, MediaVariantType.Original,
                    "fixture.bin", "application/octet-stream", ".bin", data));
                media.MarkReady(null, null, null);
                return media;
            }

            db.Media.Add(Source());
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var fingerprint = new string('A', 64);
            var key = MediaObjectAddress.Create(owner, mediaId, binaryId, MediaVariantType.Original).Key;
            var client = new OrphanCleanupClient(key);
            using var store = new S3MediaObjectStore(client, "private-fixtures", fingerprint);
            Assert.True(await new MediaObjectCopyExecutor(db, store).CopyAndVerifyAsync(mediaId, binaryId, owner));
            var original = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync();
            Assert.NotNull(original.VerifiedAtUtc);
            var start = DateTimeOffset.UtcNow;
            var clock = new OrphanTestClock(start.AddTicks(-(start.Ticks % 10)).AddSeconds(1));
            var cleanup = new MediaObjectOrphanCleanup(db, store, clock);
            Assert.Empty(await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 100));
            Assert.Equal(MediaObjectOrphanCleanup.Outcome.Ineligible, await cleanup.CleanupOneAsync(binaryId));
            Assert.Equal(0, client.DeleteCalls);

            await db.Media.Where(m => m.Id == mediaId).ExecuteDeleteAsync();
            var candidates = await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 1);
            Assert.Equal(binaryId, Assert.Single(candidates).BinaryId);
            Assert.Empty(await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 1, candidates[0]));
            Assert.Equal(MediaObjectOrphanCleanup.Outcome.Quarantined, await cleanup.CleanupOneAsync(binaryId));
            Assert.Equal(0, client.DeleteCalls);
            var tombstone = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync();
            Assert.NotNull(tombstone.OrphanedAtUtc);
            Assert.Equal(original.VerifiedAtUtc, tombstone.VerifiedAtUtc);
            Assert.Empty(await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 100));
            Assert.Equal(MediaObjectOrphanCleanup.Outcome.Quarantined, await cleanup.CleanupOneAsync(binaryId));
            Assert.Equal(0, client.DeleteCalls);

            // Deliberate fixture-only identity reuse cannot resurrect a terminal
            // object or permit cleanup while ANY source row exists.
            db.Media.Add(Source());
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new MediaObjectWriteIntentRepository(db).ReserveAsync(mediaId, binaryId, owner, fingerprint));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new MediaObjectWriteIntentRepository(db).RecordVerifiedCopyAsync(original));
            clock.Advance(TimeSpan.FromHours(25));
            Assert.Empty(await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 100));
            Assert.Equal(MediaObjectOrphanCleanup.Outcome.Ineligible, await cleanup.CleanupOneAsync(binaryId));
            Assert.Equal(0, client.DeleteCalls);
            await db.Media.Where(m => m.Id == mediaId).ExecuteDeleteAsync();

            // Destination drift must not issue a deletion, even for an old orphan.
            using (var otherStore = new S3MediaObjectStore(new OrphanCleanupClient(key), "private-fixtures", new string('B', 64)))
            {
                var other = new MediaObjectOrphanCleanup(db, otherStore, clock);
                Assert.Empty(await other.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 100));
                Assert.Equal(MediaObjectOrphanCleanup.Outcome.Ineligible, await other.CleanupOneAsync(binaryId));
            }
            Assert.Equal(binaryId, Assert.Single(await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 100)).BinaryId);
            Assert.Equal(MediaObjectOrphanCleanup.Outcome.AbsenceConfirmed, await cleanup.CleanupOneAsync(binaryId));
            Assert.Equal(1, client.DeleteCalls);
            Assert.Null(client.Body);

            // A previously started PUT may finish late: the next sweep can
            // remove it because the terminal journal is deliberately retained.
            client.Body = data;
            Assert.Equal(MediaObjectOrphanCleanup.Outcome.AbsenceConfirmed, await cleanup.CleanupOneAsync(binaryId));
            Assert.Equal(2, client.DeleteCalls);
            Assert.Null(client.Body);
            var retained = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync();
            Assert.Equal(tombstone.OrphanedAtUtc, retained.OrphanedAtUtc);
            Assert.Equal(original.ContentSha256, retained.ContentSha256);
            Assert.Equal(binaryId, Assert.Single(await cleanup.ListAfterAsync(clock.GetUtcNow().UtcDateTime, 100)).BinaryId);

            // Actual provider-backed Hangfire hash and lock, separate storage
            // instances simulate a worker restart. Never start a job server.
            var jobStorage = MediaJobStorage.Create(database, prepareSchema: true);
            var restartedStorage = MediaJobStorage.Create(database, prepareSchema: false);
            var sweep = new MediaObjectOrphanSweep(jobStorage, cleanup);
            var restarted = new MediaObjectOrphanSweep(restartedStorage, cleanup);
            string? StoredCheckpoint()
            {
                using var connection = restartedStorage.GetConnection();
                var entries = connection.GetAllEntriesFromHash(MediaObjectOrphanSweep.StateKey);
                return entries is not null && entries.TryGetValue("checkpoint", out var value) ? value : null;
            }
            void PutCheckpoint(string value)
            {
                using var connection = jobStorage.GetConnection();
                using var transaction = connection.CreateWriteTransaction();
                transaction.SetRangeInHash(MediaObjectOrphanSweep.StateKey,
                    new Dictionary<string, string> { ["checkpoint"] = value });
                transaction.Commit();
            }

            Assert.Null(StoredCheckpoint());
            client.Body = data;
            client.FailDelete = true;
            await Assert.ThrowsAsync<IOException>(() => sweep.RunAsync(1));
            Assert.Null(StoredCheckpoint());
            Assert.Equal(data, client.Body);
            client.FailDelete = false;
            var first = await sweep.RunAsync(1);
            Assert.Equal(1, first.Scanned);
            Assert.Equal(1, first.AbsenceConfirmed);
            Assert.False(first.CycleComplete);
            var saved = Assert.IsType<string>(StoredCheckpoint());
            Assert.DoesNotContain(owner.UserId.ToString(), saved);
            Assert.DoesNotContain(key, saved);
            client.Body = data; // late write while the cycle is paused
            var complete = await restarted.RunAsync(1);
            Assert.True(complete.CycleComplete);
            Assert.Equal(0, complete.Scanned);
            Assert.Equal(data, client.Body);
            var completedState = Assert.IsType<string>(StoredCheckpoint());
            Assert.NotEqual(saved, completedState);

            client.FailDelete = true;
            await Assert.ThrowsAsync<IOException>(() => restarted.RunAsync(1));
            Assert.Equal(completedState, StoredCheckpoint());
            client.FailDelete = false;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restarted.RunAsync(1, cancelled.Token));
            }
            Assert.Equal(completedState, StoredCheckpoint());

            // Destination drift and malformed state must fail even before a
            // scan or remote call, rather than resetting a durable cursor.
            using (var wrongStore = new S3MediaObjectStore(new OrphanCleanupClient(key), "private-fixtures", new string('B', 64)))
            {
                var wrong = new MediaObjectOrphanSweep(jobStorage, new MediaObjectOrphanCleanup(db, wrongStore, clock));
                await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.RunAsync());
                Assert.Equal(completedState, StoredCheckpoint());
            }
            PutCheckpoint("{}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RunAsync());
            Assert.Equal(data, client.Body);
            PutCheckpoint(completedState);

            var repeated = await restarted.RunAsync();
            Assert.True(repeated.CycleComplete);
            Assert.Equal(1, repeated.AbsenceConfirmed);
            Assert.Null(client.Body);
            Assert.Equal(1, await db.Set<MediaObjectWriteIntent>().CountAsync());

            // Registration and execution use the same explicit flag. No job
            // server starts here; invoke the registered job entry point.
            var jobConfig = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var resolutions = 0;
            using var jobServices = new ServiceCollection()
                .AddSingleton<IRecurringJobManager>(new RecurringJobManager(jobStorage))
                .AddScoped<MediaObjectOrphanSweep>(_ =>
                {
                    resolutions++;
                    return restarted;
                }).BuildServiceProvider();
            var job = new MediaObjectOrphanJob(jobServices.GetRequiredService<IServiceScopeFactory>(),
                jobConfig, NullLogger<MediaObjectOrphanJob>.Instance);
            string? RegisteredCron()
            {
                using var connection = restartedStorage.GetConnection();
                var entries = connection.GetAllEntriesFromHash("recurring-job:" + MediaObjectOrphanJob.RecurringId);
                return entries is not null && entries.TryGetValue("Cron", out var value) ? value : null;
            }

            client.Body = data;
            var beforeJob = Assert.IsType<string>(StoredCheckpoint());
            MediaObjectOrphanJob.RegisterIfEnabled(jobServices, jobConfig);
            await job.RunAsync(default);
            Assert.Null(RegisteredCron());
            Assert.Equal(0, resolutions);
            Assert.Equal(beforeJob, StoredCheckpoint());
            Assert.Equal(data, client.Body);

            jobConfig[MediaObjectOrphanJob.EnabledKey] = "true";
            Assert.Throws<InvalidOperationException>(() => MediaObjectOrphanJob.RegisterIfEnabled(jobServices, jobConfig));
            Assert.Null(RegisteredCron());
            jobConfig["FileStorage:ObjectStorage:Endpoint"] = "https://storage.invalid";
            jobConfig["FileStorage:ObjectStorage:Bucket"] = "private-fixtures";
            jobConfig["FileStorage:ObjectStorage:Region"] = "us-east-1";
            jobConfig["FileStorage:ObjectStorage:AccessKey"] = "fixture";
            jobConfig["FileStorage:ObjectStorage:SecretKey"] = "fixture";
            MediaObjectOrphanJob.RegisterIfEnabled(jobServices, jobConfig);
            Assert.Equal(MediaObjectOrphanJob.Schedule, RegisteredCron());

            client.FailDelete = true;
            var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync(default));
            Assert.Null(failed.InnerException);
            Assert.DoesNotContain("Synthetic", failed.Message);
            Assert.Equal(beforeJob, StoredCheckpoint());
            client.FailDelete = false;
            await job.RunAsync(default);
            Assert.Equal(2, resolutions);
            Assert.Null(client.Body);
            var afterJob = Assert.IsType<string>(StoredCheckpoint());
            Assert.NotEqual(beforeJob, afterJob);

            jobConfig[MediaObjectOrphanJob.EnabledKey] = "false";
            client.Body = data;
            await job.RunAsync(default);
            Assert.Equal(2, resolutions);
            Assert.Equal(afterJob, StoredCheckpoint());
            Assert.Equal(data, client.Body);
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class OrphanTestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now = now.Add(by);
    }

    private sealed class OrphanCleanupClient(string key) : AmazonS3Client(new BasicAWSCredentials("fixture", "fixture"),
        new AmazonS3Config { ServiceURL = "https://storage.invalid", ForcePathStyle = true, AuthenticationRegion = "us-east-1" })
    {
        public byte[]? Body { get; set; }
        public int DeleteCalls { get; private set; }
        public bool FailDelete { get; set; }

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken ct = default)
        {
            Assert.Equal(key, request.Key);
            Assert.Equal("*", request.IfNoneMatch);
            using var buffer = new MemoryStream();
            await request.InputStream.CopyToAsync(buffer, ct);
            Body = buffer.ToArray();
            return new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK };
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken ct = default)
        {
            Assert.Equal(key, request.Key);
            if (Body is null)
                return Task.FromException<GetObjectResponse>(new AmazonS3Exception("Fixture key missing")
                    { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" });
            return Task.FromResult(new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.OK, ContentLength = Body.LongLength,
                ResponseStream = new MemoryStream(Body)
            });
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken ct = default)
        {
            Assert.Equal(key, request.Key);
            DeleteCalls++;
            if (FailDelete) throw new IOException("Synthetic interrupted delete.");
            Body = null;
            return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
        }
    }
}
