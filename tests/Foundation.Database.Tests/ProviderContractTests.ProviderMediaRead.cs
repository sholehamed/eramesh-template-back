using Amazon.Runtime;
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
using System.Data.Common;
using System.Net;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Provider_reader_uses_selected_verified_object_without_relational_fallback()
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
            var media = Media.CreateOwned(Guid.NewGuid(), "fixture.bin", "application/octet-stream", data.LongLength,
                MediaType.File, owner.UserId, owner.TenantId);
            var binary = MediaBinary.Create(Guid.Parse("00000000-0000-0000-0000-000000000001"),
                media.Id, MediaVariantType.Original, "fixture.bin", "application/octet-stream", ".bin", data);
            var duplicate = MediaBinary.Create(Guid.Parse("00000000-0000-0000-0000-000000000002"),
                media.Id, MediaVariantType.Original, "duplicate.bin", "application/octet-stream", ".bin", [9, 8, 7, 6]);
            media.AddBinary(binary);
            media.AddBinary(duplicate);
            media.MarkReady(null, null, null);
            db.Media.Add(media);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var fingerprint = new string('A', 64);
            var destination = fingerprint;
            var expectedKey = MediaObjectAddress.Create(owner, media.Id, binary.Id, MediaVariantType.Original).Key;
            byte[]? body = data;
            int factories = 0, remoteReads = 0;
            Func<Task>? duringRead = null;

            S3MediaObjectStore CreateReader()
            {
                factories++;
                return new S3MediaObjectStore(new ProviderReadClient(async request =>
                {
                    remoteReads++;
                    Assert.Equal(expectedKey, request.Key);
                    if (duringRead is not null)
                        await duringRead();
                    if (body is null)
                        throw new AmazonS3Exception("Fixture key missing")
                            { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
                    return new GetObjectResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK, ContentLength = body.LongLength,
                        ResponseStream = new MemoryStream(body)
                    };
                }), "private-fixtures", destination);
            }

            var reader = new ProviderMediaContentReader(db, CreateReader);
            async Task<MediaDownloadResult?> Open(MediaOwnerScope scope) =>
                await reader.OpenDownloadStreamAsync(media.Id, MediaVariantType.Original, scope);
            async Task AssertRead()
            {
                await using var download = await Open(owner);
                Assert.NotNull(download);
                Assert.Equal("fixture.bin", download!.FileName);
                Assert.Equal(data.LongLength, download.ContentLength);
                using var buffer = new MemoryStream();
                await download.Content.CopyToAsync(buffer);
                Assert.Equal(data, buffer.ToArray());
            }

            // Relational route does not create/configure the SDK at all.
            await AssertRead();
            Assert.Equal(0, factories);
            using (var writer = new S3MediaObjectStore(new LostAckObjectClient { LoseAcknowledgement = false },
                "private-fixtures", fingerprint))
                Assert.True(await new MediaObjectCopyExecutor(db, writer).CopyAndVerifyAsync(media.Id, binary.Id, owner));

            var journal = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync();
            Assert.NotNull(journal.VerifiedAtUtc);
            // Fixture only: no production publication writer is registered yet.
            await db.MediaBinaries.Where(b => b.Id == binary.Id).ExecuteUpdateAsync(setters => setters
                .SetProperty(b => b.StorageProvider, MediaStorageProvider.ObjectStorage)
                .SetProperty(b => b.StorageLocator, expectedKey));

            // The object row must retain the full-size relational copy for now.
            await Assert.ThrowsAnyAsync<DbException>(() => db.MediaBinaries.Where(b => b.Id == binary.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(b => b.Data, new byte[] { 1 })));
            Assert.Null(await Open(new MediaOwnerScope(owner.UserId, Guid.NewGuid())));
            Assert.Null(await Open(new MediaOwnerScope(Guid.NewGuid(), owner.TenantId)));
            Assert.Equal(0, factories);
            await AssertRead();
            Assert.Equal(1, remoteReads);

            // Missing configuration fails rather than falling back to the DB;
            // this also covers the direct repository constructor without DI.
            await Assert.ThrowsAsync<InvalidOperationException>(() => new MediaRepository(db)
                .OpenDownloadStreamAsync(media.Id, MediaVariantType.Original, owner));
            body = [8, 8, 8, 8];
            await Assert.ThrowsAsync<IOException>(() => Open(owner));
            body = null;
            await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => Open(owner));
            body = data;
            destination = new string('B', 64);
            var reads = remoteReads;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(owner));
            Assert.Equal(reads, remoteReads);
            destination = fingerprint;

            // Neither wrong locator nor unverified journal is a reason to try
            // the retained relational bytes or the alternate variant ID.
            await db.MediaBinaries.Where(b => b.Id == binary.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(b => b.StorageLocator, expectedKey + "/invalid"));
            var oldFactories = factories;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(owner));
            Assert.Equal(oldFactories, factories);
            await db.MediaBinaries.Where(b => b.Id == binary.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(b => b.StorageLocator, expectedKey));
            await db.Set<MediaObjectWriteIntent>().Where(x => x.Id == binary.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(x => x.VerifiedAtUtc, (DateTime?)null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(owner));
            Assert.Equal(oldFactories, factories);
            await db.Set<MediaObjectWriteIntent>().Where(x => x.Id == binary.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(x => x.VerifiedAtUtc, journal.VerifiedAtUtc));

            // Remote body finishes after source removal: discard the verified
            // buffer before exposing it, retain the independent journal.
            duringRead = async () =>
            {
                await using var independent = new AppDbContext(options.Options);
                await independent.Media.Where(m => m.Id == media.Id).ExecuteDeleteAsync();
            };
            Assert.Null(await Open(owner));
            Assert.True(await db.Set<MediaObjectWriteIntent>().AnyAsync(x => x.Id == binary.Id));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class ProviderReadClient(Func<GetObjectRequest, Task<GetObjectResponse>> read)
        : AmazonS3Client(new BasicAWSCredentials("fixture", "fixture"),
            new AmazonS3Config { ServiceURL = "https://storage.invalid", ForcePathStyle = true, AuthenticationRegion = "us-east-1" })
    {
        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return read(request);
        }
    }
}
