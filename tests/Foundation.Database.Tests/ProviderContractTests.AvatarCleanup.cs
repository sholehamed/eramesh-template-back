using System.Data.Common;
using Dapper;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Modules.System.FileStorage.Infrastructure.Jobs;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Util;
using OpenIddict.Abstractions;
using Server.Media;
using SkiaSharp;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Avatar_cleanup_reclaims_only_aged_terminal_unreferenced_media_in_bounded_batches()
    {
        var identityDatabase = CreateDisposableDatabase();
        var mediaDatabase = CreateDisposableDatabase();
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        identityDatabase.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        var tenant = new Tenant(Guid.NewGuid(), null, "Cleanup workspace", "cleanup-own", "cleanup-own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "cleanup-other", "cleanup-other.test") { IsActive = true };
        var actor = new User(Guid.NewGuid(), tenant.Id, "cleanup.member", null, "Test", "Member", UserType.Tenant)
        { NormalizedUserName = "CLEANUP.MEMBER", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "cleanup.foreign", null, "Test", "Foreign", UserType.Tenant)
        { NormalizedUserName = "CLEANUP.FOREIGN", PasswordHash = "fixture", IsActive = false };
        identityOptions.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, tenant.Id)));
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        mediaDatabase.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var identity = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var media = new AppDbContext(mediaOptions.Options);
        try
        {
            await identity.Database.MigrateAsync();
            await media.Database.MigrateAsync();
            var owner = new AvatarTestOwnerContext { Write = new(actor.Id, tenant.Id) };
            var writer = new AvatarMediaWriter(new AvatarMediaStore(media, owner), owner);
            var png = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Png);
            Task<Guid> Create() => writer.CreateAsync(png, "image/png");
            var active = await Create();
            var unknown = await Create();
            var recent = await Create();
            var referenced = await Create();
            var free1 = await Create();
            var free2 = await Create();
            var generic = Media.CreateOwned(Guid.NewGuid(), "avatar.png", "image/png", png.LongLength,
                MediaType.Image, actor.Id, null);
            generic.MarkReady(64, 64, null);
            media.Media.Add(generic);
            await media.SaveChangesAsync();
            media.ChangeTracker.Clear();
            actor.ImageId = active;
            foreign.ImageId = referenced;
            identity.Tenants.AddRange(tenant, other);
            identity.Users.AddRange(actor, foreign);
            await identity.SaveChangesAsync();
            identity.ChangeTracker.Clear();

            var reader = new IdentityUserAvatarMediaReader(new MediaRepository(media));
            var preview = await reader.OpenThumbnailAsync(active, actor.Id, tenant.Id, default);
            Assert.NotNull(preview);
            await preview!.Content.DisposeAsync();

            // Fixture-only SQL ages records and creates terminal markers, including
            // an inconsistent historical reference that must still prevent deletion.
            string Q(string name) => mediaDatabase.Provider == DatabaseProvider.PostgreSql ? $"\"{name}\"" : $"[{name}]";
            var now = DateTime.UtcNow;
            using (var connection = mediaDatabase.CreateConnection())
            {
                async Task Age(Guid id, DateTime? released)
                {
                    Assert.Equal(1, await connection.ExecuteAsync(
                        $"UPDATE {Q("Media")} SET {Q("CreatedAt")}=@Created, {Q("AvatarReleasedAtUtc")}=@Released WHERE {Q("Id")}=@Id",
                        new { Id = id, Created = now.AddDays(-4), Released = released }));
                }
                await Age(unknown, null);
                await Age(recent, now.AddHours(-1));
                await Age(referenced, now.AddDays(-3));
                await Age(free1, now.AddDays(-2));
                await Age(free2, now.AddDays(-2));
            }
            Assert.Null(await reader.OpenThumbnailAsync(recent, actor.Id, tenant.Id, default));
            Assert.Null(await reader.OpenThumbnailAsync(free1, actor.Id, tenant.Id, default));

            var candidates = new AvatarRetentionCandidateReader(media);
            var deletes = new AvatarRetentionDeleteWriter(media);
            var cleanup = new AvatarRetentionCleanup(candidates, deletes, identity);
            var cutoff = now.AddHours(-24);
            var all = await candidates.ListAsync(cutoff, 100);
            Assert.Equal(3, all.Count);
            var freeCandidate = all.Single(x => x.MediaId == free1);
            Assert.False(await deletes.DeleteAsync(freeCandidate with { OwnerTenantId = other.Id }, cutoff));
            Assert.False(await deletes.DeleteAsync(freeCandidate with { ReleasedAtUtc = freeCandidate.ReleasedAtUtc.AddSeconds(-1) }, cutoff));
            await Assert.ThrowsAsync<ArgumentException>(() => deletes.DeleteAsync(freeCandidate, now));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cleanup.RunBatchAsync(101));

            // The Identity read must succeed; an outage is not proof of no reference.
            await using (var unavailable = new IdentityDbContext(
                new DbContextOptionsBuilder<IdentityDbContext>(identityOptions.Options)
                    .AddInterceptors(new FailAvatarReferenceRead()).Options, new TenantContext()))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new AvatarRetentionCleanup(candidates, deletes, unavailable).RunBatchAsync(100));
            }
            Assert.Equal(7, await media.Media.CountAsync());
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cleanup.RunCycleSliceAsync(1, 11));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cleanup.RunCycleSliceAsync(0, 1));
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    cleanup.RunCycleSliceAsync(1, 1, ct: cancelled.Token));
            }
            var first = await cleanup.RunCycleSliceAsync(1, 1);
            Assert.Equal(1, first.Batches);
            Assert.Equal(1, first.Scanned);
            Assert.Equal(1, first.Referenced);
            Assert.Equal(0, first.Deleted);
            Assert.Equal(referenced, first.Next!.After.MediaId);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                cleanup.RunCycleSliceAsync(1, 1, first.Next with { CutoffUtc = now }));
            // Resuming an invocation after a crash uses the same durable input.
            var second = await cleanup.RunCycleSliceAsync(1, 1, first.Next);
            Assert.Equal(1, second.Deleted);
            Assert.Equal(first.Next.CutoffUtc, second.Next!.CutoffUtc);
            // Equal timestamps must not skip the next ID, even after deleting
            // the prior page's last row. Provider ordering determines ID order.
            var third = await cleanup.RunCycleSliceAsync(1, 2, second.Next);
            Assert.Equal(1, third.Deleted);
            Assert.Equal(2, third.Batches);
            Assert.Null(third.Next);
            Assert.Contains(second.Next.After.MediaId, new[] { free1, free2 });
            // Replaying the previous cursor after successful deletion finds no
            // remaining free row and never deletes the referenced leading page.
            var replay = await cleanup.RunCycleSliceAsync(1, 2, second.Next);
            Assert.Equal(0, replay.Scanned);
            Assert.Equal(0, replay.Deleted);
            Assert.Null(replay.Next);
            Assert.False(await deletes.DeleteAsync(freeCandidate, cutoff));
            Assert.Equal(5, await media.Media.CountAsync());
            Assert.Equal(12, await media.MediaBinaries.CountAsync());
            Assert.False(await media.MediaBinaries.AnyAsync(b => b.MediaId == free1 || b.MediaId == free2));
            foreach (var id in new[] { active, unknown, recent, referenced, generic.Id })
                Assert.True(await media.Media.AnyAsync(m => m.Id == id));
            Assert.Null(await reader.OpenThumbnailAsync(free1, actor.Id, tenant.Id, default));
            var stillActive = await reader.OpenThumbnailAsync(active, actor.Id, tenant.Id, default);
            Assert.NotNull(stillActive);
            await stillActive!.Content.DisposeAsync();
            var repeat = await cleanup.RunBatchAsync(100);
            Assert.Equal(1, repeat.Referenced);
            Assert.Equal(0, repeat.Deleted);
            Assert.Null(repeat.NextAfter);

            // A release can become eligible while an old cycle is paused.
            // It must wait for the next cycle, not extend the saved cutoff.
            var deferred = await Create();
            using (var connection = mediaDatabase.CreateConnection())
            {
                await connection.ExecuteAsync(
                    $"UPDATE {Q("Media")} SET {Q("CreatedAt")}=@Created, {Q("AvatarReleasedAtUtc")}=@Released WHERE {Q("Id")}=@Id",
                    new { Id = deferred, Created = now.AddDays(-4), Released = now.AddHours(-25) });
            }
            var oldCycle = new AvatarRetentionCleanup.CycleCursor(now.AddDays(-2), first.Next.After);
            var fixedCutoff = await cleanup.RunCycleSliceAsync(100, 2, oldCycle);
            Assert.Equal(0, fixedCutoff.Deleted);
            Assert.Null(fixedCutoff.Next);
            Assert.True(await media.Media.AnyAsync(m => m.Id == deferred));
            var newCycle = await cleanup.RunCycleSliceAsync(100, 2);
            Assert.Equal(1, newCycle.Deleted);
            Assert.Null(newCycle.Next);
            Assert.False(await media.Media.AnyAsync(m => m.Id == deferred));

            // Open a real provider sequential stream before terminal release.
            // Simulate the retention age with fixture-only SQL while that
            // stream is still open, then attempt normal reclaim concurrently.
            // SQL Server may wait for the reader, PostgreSQL may finish first;
            // both must preserve the already-open bytes and eventually reclaim.
            var streamingId = await Create();
            var download = await new MediaRepository(media).OpenDownloadStreamAsync(
                streamingId, MediaVariantType.Original, new(actor.Id, tenant.Id), default);
            Assert.NotNull(download);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<AvatarRetentionCleanup.BatchResult> ReleaseAndReclaim()
            {
                using var connection = mediaDatabase.CreateConnection();
                began.TrySetResult();
                await connection.ExecuteAsync(new CommandDefinition(
                    $"UPDATE {Q("Media")} SET {Q("CreatedAt")}=@Created, {Q("AvatarReleasedAtUtc")}=@Released WHERE {Q("Id")}=@Id",
                    new { Id = streamingId, Created = now.AddDays(-4), Released = now.AddDays(-2) },
                    cancellationToken: timeout.Token));
                return await cleanup.RunBatchAsync(100, ct: timeout.Token);
            }
            var reclaim = ReleaseAndReclaim();
            try
            {
                await began.Task.WaitAsync(timeout.Token);
                // Allow the independent provider command to contend without
                // assuming that either engine must block or finish first.
                await Task.WhenAny(reclaim, Task.Delay(150, timeout.Token));
                using var actual = new MemoryStream();
                await download!.Content.CopyToAsync(actual, timeout.Token);
                Assert.Equal(png, actual.ToArray());
            }
            finally
            {
                await download!.DisposeAsync();
                // Observe completion even on stream assertion failure.
                await reclaim;
            }
            Assert.Equal(1, (await reclaim).Deleted);
            Assert.False(await media.Media.AnyAsync(m => m.Id == streamingId));
            Assert.False(await media.MediaBinaries.AnyAsync(b => b.MediaId == streamingId));
            Assert.Null(await reader.OpenThumbnailAsync(streamingId, actor.Id, tenant.Id, default));

            // Use the actual pinned Hangfire provider, not an in-memory implementation.
            // Independent storage instances simulate a new worker/container.
            var storage = MediaJobStorage.Create(mediaDatabase, prepareSchema: true);
            var newStorage = MediaJobStorage.Create(mediaDatabase, prepareSchema: false);
            var checkpoint = new AvatarRetentionCheckpoint(storage);
            var restarted = new AvatarRetentionCheckpoint(newStorage);
            var jobConfig = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var job = new AvatarRetentionJob(checkpoint, cleanup, jobConfig,
                NullLogger<AvatarRetentionJob>.Instance);
            using var jobServices = new ServiceCollection()
                .AddSingleton<IRecurringJobManager>(new RecurringJobManager(storage))
                .BuildServiceProvider();
            string? StoredCheckpoint()
            {
                using var connection = newStorage.GetConnection();
                var entries = connection.GetAllEntriesFromHash(AvatarRetentionCheckpoint.StateKey);
                return entries is not null && entries.TryGetValue("checkpoint", out var value) ? value : null;
            }
            string? RegisteredCron()
            {
                using var connection = newStorage.GetConnection();
                var entries = connection.GetAllEntriesFromHash("recurring-job:" + AvatarRetentionJob.RecurringId);
                return entries is not null && entries.TryGetValue("Cron", out var value) ? value : null;
            }
            AvatarRetentionJob.RegisterIfEnabled(jobServices, jobConfig);
            await job.RunAsync(default);
            Assert.Null(StoredCheckpoint());
            Assert.Null(RegisteredCron());

            // Create a durable continuation without deleting fixture data.
            var position = new AvatarRetentionCleanup.CycleCursor(cutoff,
                new AvatarRetentionCandidateReader.Candidate(referenced, actor.Id, tenant.Id, now.AddDays(-3)));
            static AvatarRetentionCleanup.CycleSliceResult Result(AvatarRetentionCleanup.CycleCursor? next)
                => new(1, 1, 0, 1, 0, next);
            await checkpoint.RunAsync((cursor, _) =>
            {
                Assert.Null(cursor);
                return Task.FromResult(Result(position));
            });
            var saved = Assert.IsType<string>(StoredCheckpoint());
            Assert.DoesNotContain(actor.Id.ToString(), saved);
            Assert.DoesNotContain(tenant.Id.ToString(), saved);

            await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RunAsync((cursor, _) =>
            {
                Assert.Equal(referenced, cursor!.After.MediaId);
                Assert.Equal(cutoff, cursor.CutoffUtc);
                throw new InvalidOperationException("Synthetic interrupted slice.");
            }));
            Assert.Equal(saved, StoredCheckpoint());
            using (var interrupted = new CancellationTokenSource())
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restarted.RunAsync((_, _) =>
                {
                    interrupted.Cancel();
                    return Task.FromResult(Result(null));
                }, interrupted.Token));
            }
            Assert.Equal(saved, StoredCheckpoint());

            // The second worker may run only after the first commits a new
            // revision. It must observe completion, not the stale cursor.
            using var jobTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstWorker = Task.Run(() => checkpoint.RunAsync(async (cursor, ct) =>
            {
                Assert.Equal(referenced, cursor!.After.MediaId);
                firstEntered.TrySetResult();
                await allowFirst.Task.WaitAsync(ct);
                return Result(null);
            }, jobTimeout.Token));
            Task<AvatarRetentionCleanup.CycleSliceResult>? secondWorker = null;
            try
            {
                await firstEntered.Task.WaitAsync(jobTimeout.Token);
                secondWorker = Task.Run(() =>
                {
                    secondStarted.TrySetResult();
                    return restarted.RunAsync((cursor, _) =>
                    {
                        Assert.Null(cursor);
                        return Task.FromResult(Result(null));
                    }, jobTimeout.Token);
                });
                await secondStarted.Task.WaitAsync(jobTimeout.Token);
                await Task.Delay(150, jobTimeout.Token);
                Assert.False(secondWorker.IsCompleted);
            }
            finally
            {
                allowFirst.TrySetResult();
                await firstWorker;
                if (secondWorker is not null) await secondWorker;
            }

            // Malformed persistent state must stop work rather than silently
            // restarting the sweep. Restore the last valid value afterward.
            var validState = Assert.IsType<string>(StoredCheckpoint());
            void PutCheckpoint(string value)
            {
                using var connection = storage.GetConnection();
                using var transaction = connection.CreateWriteTransaction();
                transaction.SetRangeInHash(AvatarRetentionCheckpoint.StateKey,
                    new Dictionary<string, string> { ["checkpoint"] = value });
                transaction.Commit();
            }
            PutCheckpoint("{\"Revision\":\"00000000-0000-0000-0000-000000000000\",\"Next\":null}");
            var invoked = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RunAsync((_, _) =>
            {
                invoked = true;
                return Task.FromResult(Result(null));
            }));
            Assert.False(invoked);
            PutCheckpoint(validState);

            // The registered job calls the real cleanup service only on opt-in,
            // and disabling it again prevents even an old queued invocation.
            var scheduledId = await Create();
            using (var connection = mediaDatabase.CreateConnection())
            {
                await connection.ExecuteAsync(
                    $"UPDATE {Q("Media")} SET {Q("CreatedAt")}=@Created, {Q("AvatarReleasedAtUtc")}=@Released WHERE {Q("Id")}=@Id",
                    new { Id = scheduledId, Created = now.AddDays(-4), Released = now.AddDays(-2) });
            }
            await job.RunAsync(default);
            Assert.True(await media.Media.AnyAsync(m => m.Id == scheduledId));
            Assert.Equal(validState, StoredCheckpoint());
            jobConfig[AvatarRetentionJob.EnabledKey] = "true";
            AvatarRetentionJob.RegisterIfEnabled(jobServices, jobConfig);
            Assert.Equal(AvatarRetentionJob.Schedule, RegisteredCron());
            await job.RunAsync(default);
            Assert.False(await media.Media.AnyAsync(m => m.Id == scheduledId));
            Assert.False(await media.MediaBinaries.AnyAsync(b => b.MediaId == scheduledId));
            var finalState = Assert.IsType<string>(StoredCheckpoint());
            jobConfig[AvatarRetentionJob.EnabledKey] = "false";
            await job.RunAsync(default);
            Assert.Equal(finalState, StoredCheckpoint());
        }
        finally
        {
            await media.Database.EnsureDeletedAsync();
            await identity.Database.EnsureDeletedAsync();
        }
    }

    private sealed class FailAvatarReferenceRead : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Synthetic unavailable Identity reference check.");
    }
}
