using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Modules.System.FileStorage.Infrastructure.Jobs;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Infrastructure.Shared.Persistence;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using System.Net;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Avatar_publication_is_exact_verified_conditional_and_retains_database_bytes()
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
            (Media Media, MediaBinary Thumbnail) Avatar()
            {
                var media = Media.CreateProfileAvatar(Guid.NewGuid(), "avatar.png", "image/png", data.LongLength,
                    owner.UserId, owner.TenantId!.Value);
                foreach (var variant in new[] { MediaVariantType.Original, MediaVariantType.Optimized, MediaVariantType.Thumbnail })
                    media.AddBinary(MediaBinary.Create(Guid.NewGuid(), media.Id, variant,
                        "avatar.png", "image/png", ".png", data));
                media.MarkReady(1, 1, null);
                return (media, media.Binaries.Single(b => b.VariantType == MediaVariantType.Thumbnail));
            }

            var (avatar, thumbnail) = Avatar();
            var (terminal, terminalBinary) = Avatar();
            var general = Media.CreateOwned(Guid.NewGuid(), "general.png", "image/png", data.LongLength,
                MediaType.Image, owner.UserId, owner.TenantId);
            var generalBinary = MediaBinary.Create(Guid.NewGuid(), general.Id, MediaVariantType.Thumbnail,
                "general.png", "image/png", ".png", data);
            general.AddBinary(generalBinary);
            general.MarkReady(1, 1, null);
            db.Media.AddRange(avatar, terminal, general);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var fingerprint = new string('A', 64);
            var client = new LostAckObjectClient { LoseAcknowledgement = false };
            using var store = new S3MediaObjectStore(client, "private-fixtures", fingerprint);
            var publish = new MediaObjectPublicationExecutor(db, store);
            Assert.False(await publish.PublishAvatarVariantAsync(avatar.Id, thumbnail.Id,
                new MediaOwnerScope(owner.UserId, Guid.NewGuid())));
            Assert.False(await publish.PublishAvatarVariantAsync(general.Id, generalBinary.Id, owner));
            Assert.Equal(0, client.GetCalls);
            Assert.Empty(await db.Set<MediaObjectWriteIntent>().AsNoTracking().ToListAsync());

            // A binary mutation while the remote PUT is in progress invalidates
            // the captured row version, even if its hash metadata did not change.
            client.BeforePut = async () =>
            {
                await using var independent = new AppDbContext(options.Options);
                await independent.MediaBinaries.Where(b => b.Id == thumbnail.Id).ExecuteUpdateAsync(setters =>
                    setters.SetProperty(b => b.Data, new byte[] { 4, 3, 2, 1 }));
            };
            Assert.False(await publish.PublishAvatarVariantAsync(avatar.Id, thumbnail.Id, owner));
            var row = await db.MediaBinaries.AsNoTracking().SingleAsync(b => b.Id == thumbnail.Id);
            Assert.Equal(MediaStorageProvider.Relational, row.StorageProvider);
            Assert.Null(row.StorageLocator);
            Assert.Equal(1, client.PutCalls);
            Assert.NotNull((await db.Set<MediaObjectWriteIntent>().AsNoTracking()
                .SingleAsync(j => j.Id == thumbnail.Id)).VerifiedAtUtc);
            // The retry must not publish the now-corrupted relational source.
            var reads = client.GetCalls;
            await Assert.ThrowsAsync<IOException>(() => publish.PublishAvatarVariantAsync(avatar.Id, thumbnail.Id, owner));
            Assert.Equal(reads, client.GetCalls);

            // Restore the fixture bytes; fresh verification reconciles the
            // already copied object, then publishes using the new row version.
            await db.MediaBinaries.Where(b => b.Id == thumbnail.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(b => b.Data, data));
            client.BeforePut = null;
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            using var services = new ServiceCollection()
                .AddScoped(_ => new AppDbContext(options.Options))
                .AddSingleton(store).BuildServiceProvider();
            var job = new AvatarPublicationJob(services.GetRequiredService<IServiceScopeFactory>(), config);
            await job.RunAsync(avatar.Id, [thumbnail.Id], owner.UserId, owner.TenantId!.Value, CancellationToken.None);
            Assert.Equal(reads, client.GetCalls);
            config[AvatarPublicationJob.EnabledKey] = "true";
            await job.RunAsync(avatar.Id, [thumbnail.Id], owner.UserId, owner.TenantId!.Value, CancellationToken.None);
            string key = MediaObjectAddress.Create(owner, avatar.Id, thumbnail.Id, MediaVariantType.Thumbnail).Key;
            row = await db.MediaBinaries.AsNoTracking().SingleAsync(b => b.Id == thumbnail.Id);
            Assert.Equal(MediaStorageProvider.ObjectStorage, row.StorageProvider);
            Assert.Equal(key, row.StorageLocator);
            Assert.Equal(data, row.Data);
            Assert.Equal(1, client.PutCalls);
            Assert.Equal(2, await db.MediaBinaries.CountAsync(b => b.MediaId == avatar.Id &&
                b.StorageProvider == MediaStorageProvider.Relational));

            // A fresh worker reconciles a committed pointer without another PUT.
            await using (var restarted = new AppDbContext(options.Options))
            {
                var retry = new MediaObjectPublicationExecutor(restarted, store);
                reads = client.GetCalls;
                Assert.True(await retry.PublishAvatarVariantAsync(avatar.Id, thumbnail.Id, owner));
                Assert.Equal(reads + 1, client.GetCalls);
                Assert.Equal(1, client.PutCalls);
                client.Body = [5, 6, 7, 8];
                await Assert.ThrowsAsync<IOException>(() => retry.PublishAvatarVariantAsync(avatar.Id, thumbnail.Id, owner));
                client.Body = data;
            }

            // Existing provider router serves the published thumbnail while the
            // original/optimized rows retain their ordinary relational route.
            var reader = new ProviderMediaContentReader(db, () => new S3MediaObjectStore(
                new ProviderReadClient(request =>
                {
                    Assert.Equal(key, request.Key);
                    return Task.FromResult(new GetObjectResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK, ContentLength = data.LongLength,
                        ResponseStream = new MemoryStream(data)
                    });
                }), "private-fixtures", fingerprint));
            await using (var download = await reader.OpenDownloadStreamAsync(avatar.Id, MediaVariantType.Thumbnail, owner))
            {
                Assert.NotNull(download);
                using var buffer = new MemoryStream();
                await download!.Content.CopyToAsync(buffer);
                Assert.Equal(data, buffer.ToArray());
            }

            // A terminal release during remote I/O prevents publication but
            // retains the journal and bytes for eventual orphan reconciliation.
            client.Body = null;
            client.BeforePut = async () =>
            {
                await using var independent = new AppDbContext(options.Options);
                await independent.Media.Where(m => m.Id == terminal.Id).ExecuteUpdateAsync(setters =>
                    setters.SetProperty(m => m.AvatarReleasedAtUtc, (DateTime?)DateTime.UtcNow));
            };
            Assert.False(await publish.PublishAvatarVariantAsync(terminal.Id, terminalBinary.Id, owner));
            row = await db.MediaBinaries.AsNoTracking().SingleAsync(b => b.Id == terminalBinary.Id);
            Assert.Equal(MediaStorageProvider.Relational, row.StorageProvider);
            Assert.Null(row.StorageLocator);
            Assert.Equal(data, row.Data);
            Assert.NotNull((await db.Set<MediaObjectWriteIntent>().AsNoTracking()
                .SingleAsync(j => j.Id == terminalBinary.Id)).VerifiedAtUtc);
            reads = client.GetCalls;
            Assert.False(await publish.PublishAvatarVariantAsync(terminal.Id, terminalBinary.Id, owner));
            Assert.Equal(reads, client.GetCalls);
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task General_image_worker_publishes_only_ready_exactly_owned_binaries_and_retains_source()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            await db.Database.MigrateAsync();
            var owner = new MediaOwnerScope(Guid.NewGuid(), null);
            byte[] data = [1, 2, 3, 255];
            var image = Media.CreateOwned(Guid.NewGuid(), "logo.png", "image/png", data.LongLength,
                MediaType.Image, owner.UserId, null);
            var binary = MediaBinary.Create(Guid.NewGuid(), image.Id, MediaVariantType.Original,
                "logo.png", "image/png", ".png", data);
            image.AddBinary(binary);
            db.Media.Add(image);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var client = new LostAckObjectClient { LoseAcknowledgement = false };
            using var store = new S3MediaObjectStore(client, "private-fixtures", new string('A', 64));
            var executor = new MediaObjectPublicationExecutor(db, store);
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            using var services = new ServiceCollection()
                .AddScoped(_ => new AppDbContext(options.Options))
                .AddSingleton(store).BuildServiceProvider();
            var job = new GeneralImagePublicationJob(services.GetRequiredService<IServiceScopeFactory>(), config);

            await job.RunAsync(image.Id, CancellationToken.None);
            config[GeneralImagePublicationJob.EnabledKey] = "true";
            await job.RunAsync(image.Id, CancellationToken.None); // still Pending
            Assert.Equal(0, client.GetCalls);
            Assert.Equal(0, client.PutCalls);

            await db.Media.Where(m => m.Id == image.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(m => m.ProcessingStatus, MediaProcessingStatus.Ready));
            Assert.False(await executor.PublishAvatarVariantAsync(image.Id, binary.Id, owner));
            Assert.False(await executor.PublishGeneralImageVariantAsync(image.Id, binary.Id,
                new MediaOwnerScope(Guid.NewGuid(), null)));
            Assert.False(await executor.PublishGeneralImageVariantAsync(image.Id, binary.Id,
                new MediaOwnerScope(owner.UserId, Guid.NewGuid())));
            Assert.Equal(0, client.PutCalls);

            // A reprocessing transition during remote I/O invalidates routing.
            client.BeforePut = async () =>
            {
                await using var independent = new AppDbContext(options.Options);
                await independent.Media.Where(m => m.Id == image.Id).ExecuteUpdateAsync(setters =>
                    setters.SetProperty(m => m.ProcessingStatus, MediaProcessingStatus.Processing));
            };
            await job.RunAsync(image.Id, CancellationToken.None);
            var row = await db.MediaBinaries.AsNoTracking().SingleAsync(b => b.Id == binary.Id);
            Assert.Equal(MediaStorageProvider.Relational, row.StorageProvider);
            Assert.Null(row.StorageLocator);
            Assert.Equal(data, row.Data);

            // The follow-up successful processing attempt can reconcile its
            // existing journal/object using the same stable original ID.
            client.BeforePut = null;
            await db.Media.Where(m => m.Id == image.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(m => m.ProcessingStatus, MediaProcessingStatus.Ready));
            await job.RunAsync(image.Id, CancellationToken.None);
            row = await db.MediaBinaries.AsNoTracking().SingleAsync(b => b.Id == binary.Id);
            Assert.Equal(MediaStorageProvider.ObjectStorage, row.StorageProvider);
            Assert.Equal(MediaObjectAddress.Create(owner, image.Id, binary.Id, MediaVariantType.Original).Key, row.StorageLocator);
            Assert.Equal(data, row.Data);

            var reader = new ProviderMediaContentReader(db, () => new S3MediaObjectStore(
                new ProviderReadClient(request =>
                {
                    Assert.Equal(row.StorageLocator, request.Key);
                    return Task.FromResult(new GetObjectResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK, ContentLength = data.LongLength,
                        ResponseStream = new MemoryStream(data)
                    });
                }), "private-fixtures", new string('A', 64)));
            await using (var download = await reader.OpenDownloadStreamAsync(image.Id, MediaVariantType.Original, owner))
            {
                Assert.NotNull(download);
                using var buffer = new MemoryStream();
                await download!.Content.CopyToAsync(buffer);
                Assert.Equal(data, buffer.ToArray());
            }
            Assert.Null(await reader.OpenDownloadStreamAsync(image.Id, MediaVariantType.Original,
                new MediaOwnerScope(Guid.NewGuid(), null)));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
